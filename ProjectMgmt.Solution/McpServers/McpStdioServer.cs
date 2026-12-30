namespace ProjectMgmt.Solution.McpServers;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DeliveryIntelligence.Infrastructure;
using IdentityExperience.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Planning.Infrastructure;
using Planning.Infrastructure.Services;
using ProjectMgmt.Core.Security;

/// <summary>
/// Ngữ cảnh xác thực phạm vi fail-closed cho chế độ máy chủ MCP Stdio (JSON-RPC 2.0).
/// Đọc cấu hình danh tính và API token từ biến môi trường và IConfiguration.
/// </summary>
internal sealed record McpScopeAuthContext(
    Guid? UserId,
    Guid? OrgId,
    IReadOnlySet<Guid> AllowedProjectIds,
    string? ProvidedApiToken,
    string? ExpectedApiToken)
{
    public static McpScopeAuthContext FromEnvironment(IConfiguration? configuration)
    {
        var userIdStr = Environment.GetEnvironmentVariable("PROJECTMGMT_MCP_USER_ID");
        var orgIdStr = Environment.GetEnvironmentVariable("PROJECTMGMT_MCP_ORG_ID");
        var allowedRaw = Environment.GetEnvironmentVariable("PROJECTMGMT_MCP_ALLOWED_PROJECTS");
        var providedToken = Environment.GetEnvironmentVariable("PROJECTMGMT_API_TOKEN");
        var expectedToken = configuration?["Ai:McpServer:ApiToken"]
            ?? Environment.GetEnvironmentVariable("PROJECTMGMT_MCP_SERVER_API_TOKEN");

        Guid? userId = Guid.TryParse(userIdStr?.Trim(), out var u) && u != Guid.Empty ? u : null;
        Guid? orgId = Guid.TryParse(orgIdStr?.Trim(), out var o) && o != Guid.Empty ? o : null;

        var allowed = new HashSet<Guid>();
        if (!string.IsNullOrWhiteSpace(allowedRaw))
        {
            foreach (var token in allowedRaw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Guid.TryParse(token, out var pid) && pid != Guid.Empty)
                {
                    allowed.Add(pid);
                }
            }
        }

        return new McpScopeAuthContext(
            userId,
            orgId,
            allowed,
            string.IsNullOrWhiteSpace(providedToken) ? null : providedToken.Trim(),
            string.IsNullOrWhiteSpace(expectedToken) ? null : expectedToken.Trim());
    }
}

/// <summary>
/// Máy chủ Model Context Protocol (MCP) chuẩn JSON-RPC 2.0 qua luồng Stdio tích hợp trực tiếp trong ProjectMgmt.Solution.
/// Dùng chung 100% định nghĩa và logic thực thi 8 công cụ từ IMcpToolRegistry mà không nhân bản mã nguồn.
/// Kích hoạt bằng tham số dòng lệnh: dotnet run --project ProjectMgmt.Solution -- --mcp-stdio
/// </summary>
public static class McpStdioServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "ProjectMgmt-AiSprintPlanner-McpServer";
    public const string ServerVersion = "1.0.0";

    /// <summary>
    /// Kiểm tra xem tiến trình có được khởi chạy ở chế độ máy chủ MCP Stdio hay không.
    /// </summary>
    public static bool ShouldRunStdioMode(string[] args)
    {
        if (args == null || args.Length == 0)
        {
            return false;
        }

        return args.Any(a =>
            string.Equals(a, "--mcp-stdio", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Xác định thư mục ContentRoot (ProjectMgmt.Solution) kể cả khi tiến trình Stdio được khởi chạy từ client ngoài
    /// như Claude Desktop hoặc Cursor IDE với working directory bất kỳ.
    /// </summary>
    public static string ResolveContentRootPath()
    {
        var cwd = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(cwd, "ProjectMgmt.Solution.csproj")) ||
            File.Exists(Path.Combine(cwd, "appsettings.json")))
        {
            return cwd;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "ProjectMgmt.Solution.csproj")))
            {
                return current.FullName;
            }

            var nestedSolution = Path.Combine(current.FullName, "ProjectMgmt.Solution");
            if (File.Exists(Path.Combine(nestedSolution, "ProjectMgmt.Solution.csproj")))
            {
                return nestedSolution;
            }

            current = current.Parent;
        }

        return AppContext.BaseDirectory;
    }

    /// <summary>
    /// Chạy vòng lặp JSON-RPC 2.0 trên Standard Input / Standard Output sử dụng DI container của ProjectMgmt.Solution.
    /// </summary>
    public static async Task RunAsync(
        IServiceProvider rootServices,
        IConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var authContext = McpScopeAuthContext.FromEnvironment(configuration);

        using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (!cancellationToken.IsCancellationRequested &&
               await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var request = JsonNode.Parse(line);
                if (request is not JsonObject jsonReq)
                {
                    continue;
                }

                await using var scope = rootServices.CreateAsyncScope();
                var response = await ProcessJsonRpcRequestAsync(
                    jsonReq,
                    authContext,
                    scope.ServiceProvider,
                    cancellationToken);

                if (response != null)
                {
                    await writer.WriteLineAsync(response.ToJsonString());
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var errorResponse = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = ex.Message
                    }
                };
                await writer.WriteLineAsync(errorResponse.ToJsonString());
            }
        }
    }

    /// <summary>
    /// Xử lý một thông điệp JSON-RPC 2.0 bằng DI scope của ứng dụng.
    /// </summary>
    internal static async Task<JsonObject?> ProcessJsonRpcRequestAsync(
        JsonObject jsonReq,
        McpScopeAuthContext authContext,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken = default)
    {
        var method = jsonReq["method"]?.GetValue<string>();
        if (method == "initialize")
        {
            return BuildInitializeResponse(jsonReq["id"]);
        }

        if (method == "notifications/initialized")
        {
            return null;
        }

        var registry = scopedServices.GetRequiredService<IMcpToolRegistry>();
        var planning = scopedServices.GetRequiredService<PlanningDbContext>();
        var identity = scopedServices.GetRequiredService<IdentityExperienceDbContext>();

        return await ProcessWithDependenciesAsync(
            jsonReq,
            authContext,
            registry,
            planning,
            identity,
            cancellationToken);
    }

    /// <summary>
    /// Xử lý một thông điệp JSON-RPC 2.0 với các DbContext factory độc lập (phục vụ kiểm thử đơn vị và nhúng không cần host web).
    /// Thực thi trực tiếp qua bộ McpToolRegistry hợp nhất của ProjectMgmt.Solution.
    /// </summary>
    internal static async Task<JsonObject?> ProcessJsonRpcRequestAsync(
        JsonObject jsonReq,
        McpScopeAuthContext authContext,
        Func<PlanningDbContext> planningFactory,
        Func<DeliveryIntelligenceDbContext> deliveryFactory,
        Func<IdentityExperienceDbContext> identityFactory,
        ISpecHubStorageService? specStorage = null,
        CancellationToken cancellationToken = default)
    {
        var method = jsonReq["method"]?.GetValue<string>();
        if (method == "initialize")
        {
            return BuildInitializeResponse(jsonReq["id"]);
        }

        if (method == "notifications/initialized")
        {
            return null;
        }

        await using var planning = planningFactory();
        await using var delivery = deliveryFactory();
        await using var identity = identityFactory();

        var storage = specStorage ?? new FallbackNoOpSpecHubStorage();
        var registry = new McpToolRegistry(
            new SpecHubTools(planning, storage, NullLogger<SpecHubTools>.Instance),
            new BacklogTools(delivery, planning),
            new SprintTools(planning, delivery),
            new TeamTools(planning, identity, delivery),
            new PlanningTools(planning, delivery),
            NullLogger<McpToolRegistry>.Instance);

        return await ProcessWithDependenciesAsync(
            jsonReq,
            authContext,
            registry,
            planning,
            identity,
            cancellationToken);
    }

    private static async Task<JsonObject?> ProcessWithDependenciesAsync(
        JsonObject jsonReq,
        McpScopeAuthContext authContext,
        IMcpToolRegistry registry,
        PlanningDbContext planning,
        IdentityExperienceDbContext identity,
        CancellationToken cancellationToken)
    {
        var id = jsonReq["id"];
        var method = jsonReq["method"]?.GetValue<string>();

        if (method == "tools/list")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["tools"] = BuildToolsList(registry)
                }
            };
        }

        if (method == "tools/call")
        {
            var toolName = jsonReq["params"]?["name"]?.GetValue<string>() ?? string.Empty;
            var arguments = jsonReq["params"]?["arguments"] as JsonObject ?? new JsonObject();

            var (authorized, authError, verifiedScope) = await AuthorizeToolCallAsync(
                arguments,
                authContext,
                planning,
                identity,
                cancellationToken);

            if (!authorized)
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id?.DeepClone(),
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32001,
                        ["message"] = authError ?? "Unauthorized project scope access"
                    }
                };
            }

            var toolResult = await registry.ExecuteToolAsync(
                toolName,
                arguments.ToJsonString(),
                verifiedScope ?? ProjectScopeContext.Empty,
                cancellationToken);

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = toolResult
                        }
                    }
                }
            };
        }

        if (id != null)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Method '{method}' không được hỗ trợ."
                }
            };
        }

        return null;
    }

    internal static async Task<(bool Authorized, string? ErrorMessage, IProjectScopeContext? Scope)> AuthorizeToolCallAsync(
        JsonObject args,
        McpScopeAuthContext auth,
        PlanningDbContext planning,
        IdentityExperienceDbContext? identity = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(auth.ExpectedApiToken))
        {
            var expectedBytes = Encoding.UTF8.GetBytes(auth.ExpectedApiToken);
            var providedBytes = Encoding.UTF8.GetBytes(auth.ProvidedApiToken ?? string.Empty);
            if (providedBytes.Length != expectedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            {
                return (false, "Unauthorized project scope access: PROJECTMGMT_API_TOKEN không hợp lệ hoặc bị thiếu.", null);
            }
        }

        var hasProjectArg = args.ContainsKey("projectId");
        var hasDocumentArg = args.ContainsKey("documentId");
        if (!hasProjectArg && !hasDocumentArg)
        {
            return (true, null, ProjectScopeContext.Empty);
        }

        // Fail-closed: không cho phép truy vấn bất kỳ projectId/documentId nào nếu thiếu hoàn toàn danh tính phạm vi
        if (!auth.UserId.HasValue && !auth.OrgId.HasValue && auth.AllowedProjectIds.Count == 0)
        {
            return (false, "Unauthorized project scope access: Chưa cấu hình danh tính phạm vi (PROJECTMGMT_MCP_USER_ID, PROJECTMGMT_MCP_ORG_ID hoặc PROJECTMGMT_MCP_ALLOWED_PROJECTS).", null);
        }

        Guid? targetProjectId = null;
        if (hasProjectArg)
        {
            var projectIdStr = args["projectId"]?.GetValue<string>();
            if (!Guid.TryParse(projectIdStr, out var parsedProjectId) || parsedProjectId == Guid.Empty)
            {
                return (false, "Unauthorized project scope access: projectId không hợp lệ.", null);
            }
            targetProjectId = parsedProjectId;
        }

        if (hasDocumentArg)
        {
            var docIdStr = args["documentId"]?.GetValue<string>();
            if (!Guid.TryParse(docIdStr, out var parsedDocId) || parsedDocId == Guid.Empty)
            {
                return (false, "Unauthorized project scope access: documentId không hợp lệ.", null);
            }

            var doc = await planning.ProjectDocuments.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == parsedDocId, cancellationToken);
            if (doc == null)
            {
                return (false, "Unauthorized project scope access: Không tìm thấy tài liệu trong phạm vi được phép.", null);
            }

            if (targetProjectId.HasValue && targetProjectId.Value != doc.ProjectId)
            {
                return (false, "Unauthorized project scope access: documentId không thuộc projectId được yêu cầu.", null);
            }

            targetProjectId = doc.ProjectId;
        }

        if (!targetProjectId.HasValue)
        {
            return (false, "Unauthorized project scope access: Không xác định được phạm vi dự án.", null);
        }

        if (auth.AllowedProjectIds.Count > 0 && !auth.AllowedProjectIds.Contains(targetProjectId.Value))
        {
            return (false, "Unauthorized project scope access: Dự án không nằm trong danh sách PROJECTMGMT_MCP_ALLOWED_PROJECTS được cấp phép.", null);
        }

        var project = await planning.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == targetProjectId.Value && !p.IsDeleted, cancellationToken);
        if (project == null)
        {
            return (false, "Unauthorized project scope access: Dự án không tồn tại hoặc đã bị vô hiệu hóa.", null);
        }

        if (auth.OrgId.HasValue && project.OrgId != auth.OrgId.Value)
        {
            return (false, "Unauthorized project scope access: Dự án không thuộc phạm vi tổ chức PROJECTMGMT_MCP_ORG_ID.", null);
        }

        if (auth.UserId.HasValue && project.LeadUserId != auth.UserId.Value)
        {
            if (identity == null)
            {
                return (false, "Unauthorized project scope access: Thiếu ngữ cảnh kiểm tra vai trò người dùng.", null);
            }

            var isDeactivated = await identity.Users.AsNoTracking()
                .AnyAsync(u => u.Id == auth.UserId.Value && !u.IsActive, cancellationToken);
            if (isDeactivated)
            {
                return (false, "Unauthorized project scope access: Tài khoản người dùng đã bị khóa.", null);
            }

            var userRoles = await identity.UserRoles.AsNoTracking()
                .Where(ur => ur.UserId == auth.UserId.Value)
                .ToListAsync(cancellationToken);

            var hasScopedAccess = userRoles.Any(ur =>
                (string.Equals(ur.ScopeType, "Project", StringComparison.OrdinalIgnoreCase) && ur.ScopeId == project.Id) ||
                ((string.Equals(ur.ScopeType, "Organization", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(ur.ScopeType, "Org", StringComparison.OrdinalIgnoreCase)) && ur.ScopeId == project.OrgId) ||
                string.Equals(ur.ScopeType, "System", StringComparison.OrdinalIgnoreCase));

            if (!hasScopedAccess)
            {
                return (false, "Unauthorized project scope access: Người dùng không có quyền truy cập dự án hoặc tổ chức này.", null);
            }
        }

        var effectiveUserId = auth.UserId
            ?? (project.LeadUserId != Guid.Empty ? project.LeadUserId : project.Id);

        return (true, null, ProjectScopeContext.Create(project.OrgId, project.Id, effectiveUserId));
    }

    private static JsonObject BuildInitializeResponse(JsonNode? id)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject()
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = ServerName,
                    ["version"] = ServerVersion
                }
            }
        };
    }

    private static JsonArray BuildToolsList(IMcpToolRegistry registry)
    {
        var arr = new JsonArray();
        foreach (var def in registry.GetToolDefinitions())
        {
            arr.Add(new JsonObject
            {
                ["name"] = def.Name,
                ["description"] = def.Description,
                ["inputSchema"] = def.ParametersSchema.DeepClone()
            });
        }
        return arr;
    }

    private sealed class FallbackNoOpSpecHubStorage : ISpecHubStorageService
    {
        public string GetProjectRootPath(string organizationName, string projectName) => string.Empty;
        public Task<string> EnsureProjectFolderAsync(string organizationName, string projectName, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<string> CreateFolderAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(relativePath);
        public Task<string> WriteTextFileAsync(string organizationName, string projectName, string relativePath, string content, CancellationToken cancellationToken = default) => Task.FromResult(relativePath);
        public Task<(string RelativePath, long FileSize)> SaveUploadedFileAsync(string organizationName, string projectName, string relativePath, Stream stream, CancellationToken cancellationToken = default) => Task.FromResult((relativePath, 0L));
        public Task<string> ReadTextFileAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<(Stream Stream, string ContentType, string FileName)> GetFileStreamAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<(Stream, string, string)>((Stream.Null, "application/octet-stream", Path.GetFileName(relativePath)));
        public Task<DocxPreviewDto> ExtractDocxPreviewAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(new DocxPreviewDto(Path.GetFileName(relativePath), string.Empty, string.Empty));
        public Task<XlsxPreviewDto> ExtractXlsxPreviewAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(new XlsxPreviewDto(Path.GetFileName(relativePath), []));
        public Task DeleteAsync(string organizationName, string projectName, string relativePath, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(string organizationName, string projectName, string oldRelativePath, string newRelativePath, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

