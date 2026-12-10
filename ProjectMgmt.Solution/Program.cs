using DeliveryIntelligence.Application.Dto;
using DeliveryIntelligence.Application.IServices;
using DeliveryIntelligence.Application.Services;
using DeliveryIntelligence.Domain.IRepositories;
using DeliveryIntelligence.Infrastructure;
using DeliveryIntelligence.Infrastructure.Repositories;
using FluentValidation;
using IdentityExperience.Application.IServices;
using IdentityExperience.Application.Services;
using IdentityExperience.Domain.IRepositories;
using IdentityExperience.Infrastructure;
using IdentityExperience.Infrastructure.Repository;
using IdentityExperience.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Planning.Infrastructure;
using Planning.Infrastructure.Services;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Modules.IdentityExperience.Application.Services;
using ProjectMgmt.Modules.Planning.ProjectManagement.Application.IServices;
using ProjectMgmt.Modules.Planning.ProjectManagement.Application.Services;
using ProjectMgmt.Modules.Planning.ProjectManagement.Domain.IRepositories;
using ProjectMgmt.Modules.Planning.ProjectManagement.Infrastructure.Repositories;
using ProjectMgmt.ProjectManagement.Contracts;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Realtime;
using ProjectMgmt.Solution.Services;
using ProjectMgmt.Solution.Services.Ai.Rag;
using DeliveryIntelligence.Infrastructure.Services.Rag;
using Serilog;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using MySqlConnector;
using ProjectMgmt.Core.Ai;
using ProjectMgmt.Core.Staging;
using ProjectMgmt.Core.VectorSearch;
using ProjectMgmt.Core.Tracing;
using ProjectMgmt.Solution.McpServers;
using ProjectMgmt.Solution.Services.Ai;
using ProjectMgmt.Solution.Services.Ai.Adapters;

var isMcpStdioMode = McpStdioServer.ShouldRunStdioMode(args);
var hostArgs = isMcpStdioMode
    ? args.Where(a => !string.Equals(a, "--mcp-stdio", StringComparison.OrdinalIgnoreCase)
                   && !string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase)).ToArray()
    : args;
var builder = isMcpStdioMode
    ? WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = hostArgs,
        ContentRootPath = McpStdioServer.ResolveContentRootPath()
    })
    : WebApplication.CreateBuilder(hostArgs);

builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddJsonFile("local.settings.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

var logFilePath = Path.Combine(
    builder.Environment.ContentRootPath,
    "Logs",
    "ProjectMgmt-.log");

builder.Host.UseSerilog((context, services, loggerConfiguration) =>
{
    loggerConfiguration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.File(
            logFilePath,
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            formatProvider: CultureInfo.InvariantCulture,
            shared: true);

    if (!isMcpStdioMode)
    {
        loggerConfiguration.WriteTo.Console(formatProvider: CultureInfo.InvariantCulture);
    }
});

var connectionString = builder.Configuration.GetConnectionString("ProjectMgmt");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Missing ConnectionStrings:ProjectMgmt. Configure it with User Secrets or ConnectionStrings__ProjectMgmt.");
}

var serverVersionText = builder.Configuration["Database:ServerVersion"] ?? "8.0.46";
var serverVersion = new MySqlServerVersion(Version.Parse(serverVersionText));

builder.Services.AddControllers();
builder.Services.AddScoped<ProjectAccess>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ProjectMgmt API",
        Version = "v1",
        Description = "API cho hệ thống quản lý dự án ProjectMgmt."
    });

    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Description = "Nhập JWT token để xác thực một lần cho tất cả API. Hệ thống sẽ tự động gửi kèm Authorization header.",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    };

    options.AddSecurityDefinition(JwtBearerDefaults.AuthenticationScheme, securityScheme);

    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference(JwtBearerDefaults.AuthenticationScheme, document)] = new List<string>()
    });
});
var jwtIssuer = builder.Configuration["Jwt:Issuer"];
var jwtAudience = builder.Configuration["Jwt:Audience"];
var jwtSigningKey = builder.Configuration["Jwt:SigningKey"];
if (string.IsNullOrWhiteSpace(jwtIssuer)
    || string.IsNullOrWhiteSpace(jwtAudience)
    || string.IsNullOrWhiteSpace(jwtSigningKey)
    || Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
{
    throw new InvalidOperationException(
        "Missing secure JWT configuration. Set Jwt:Issuer, Jwt:Audience and Jwt:SigningKey (at least 32 UTF-8 bytes)."
    );
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"].ToString();
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    accessToken = context.Request.Query["token"].ToString();
                }

                if (!string.IsNullOrWhiteSpace(accessToken))
                {
                    var path = context.HttpContext.Request.Path.Value ?? "";
                    if (path.StartsWith("/hubs/notifications", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("/documents/", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("/attachments/", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Token = accessToken;
                    }
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var userIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                var securityStampValue = context.Principal?.FindFirstValue("security_stamp");
                if (!Guid.TryParse(userIdValue, out var userId)
                    || !Guid.TryParse(securityStampValue, out var tokenSecurityStamp))
                {
                    context.Fail("Token không chứa định danh bảo mật hợp lệ.");
                    return;
                }

                var identityRepository = context.HttpContext.RequestServices
                    .GetRequiredService<IIdentityRepository>();
                var user = await identityRepository.GetUserByIdAsync(userId);
                if (user is null
                    || !user.IsActive
                    || !user.IsEmailVerified
                    || user.SecurityStamp != tokenSecurityStamp)
                {
                    context.Fail("Token đã bị thu hồi hoặc tài khoản không còn hợp lệ.");
                }
                var sessionHash = context.Principal?.FindFirstValue("session_hash");
                var identityContext = context.HttpContext.RequestServices.GetRequiredService<IdentityExperienceDbContext>();
                if (string.IsNullOrEmpty(sessionHash) || !await identityContext.RefreshTokens.AsNoTracking()
                    .AnyAsync(t => t.UserId == userId && t.TokenHash == sessionHash && !t.IsRevoked && t.ExpiresAt > DateTime.UtcNow))
                    context.Fail("Phiên đăng nhập đã hết hạn hoặc bị thu hồi.");
            }
        };
    });
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});
var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? ["http://localhost:4200"];
builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
    {
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth-login", context => RateLimitPartition.GetFixedWindowLimiter(
        partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        factory: _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("auth-otp", context => RateLimitPartition.GetFixedWindowLimiter(
        partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        factory: _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
builder.Services.AddHealthChecks();
builder.Services.AddSignalR();

builder.Services.AddScoped(_ => new MySqlConnection(connectionString));

builder.Services.AddDbContext<IdentityExperienceDbContext>((_, options) =>
    options.UseMySql(
        connectionString,
        serverVersion,
        mysql =>
        {
            mysql.MigrationsHistoryTable("__EFMigrationsHistory_IdentityExperience");
            mysql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null);
        }));

builder.Services.AddDbContext<PlanningDbContext>((_, options) =>
    options.UseMySql(
        connectionString,
        serverVersion,
        mysql =>
        {
            mysql.MigrationsHistoryTable("__EFMigrationsHistory_Planning");
            mysql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null);
        }));

builder.Services.AddDbContext<DeliveryIntelligenceDbContext>((_, options) =>
    options.UseMySql(
        connectionString,
        serverVersion,
        mysql =>
        {
            mysql.MigrationsHistoryTable("__EFMigrationsHistory_DeliveryIntelligence");
            mysql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null);
        }));

// DI
builder.Services.AddScoped<IIdentityRepository, IdentityRepository>();
builder.Services.AddScoped<IProfileRepository, ProfileRepository>();
builder.Services.AddScoped<ISkillRepository, SkillRepository>();
builder.Services.AddScoped<IRbacRepository, RbacRepository>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<IAiBreakdownRepository, AiBreakdownRepository>();
builder.Services.AddScoped<IAccountServices, AccountServices>();
builder.Services.AddScoped<IProfileServices, ProfileServices>();
builder.Services.AddScoped<ISkillServices, SkillServices>();
builder.Services.AddScoped<IRoleServices, RoleServices>();
builder.Services.AddScoped<INotificationServices, NotificationServices>();
builder.Services.AddScoped<IAiBreakdownServices, AiBreakdownServices>();
builder.Services.AddScoped<IForYouServices, ForYouServices>();
builder.Services.AddScoped<IAiBreakdownInference, FakeAiBreakdownInference>();
builder.Services.AddScoped<IAiIssueSourceReader, AiIssueSourceReader>();
builder.Services.AddScoped<IAiBreakdownApplyCoordinator, AiBreakdownApplyCoordinator>();
builder.Services.AddScoped<IUserWorkReader, UserWorkReader>();
builder.Services.AddScoped<IAvatarStorage, LocalAvatarStorage>();
builder.Services.AddScoped<ISpecHubStorageService, SpecHubStorageService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserContext, CurrentUserContext>();
builder.Services.AddScoped<IPermissionEvaluator, PermissionEvaluator>();
builder.Services.AddScoped<IRoleAssignmentService, RoleAssignmentService>();
builder.Services.AddScoped<IWorkspaceProvisioningService, WorkspaceProvisioningService>();
builder.Services.AddScoped<IPasswordService, PasswordService>();
builder.Services.AddScoped<IOtpCodeService, OtpCodeService>();
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<INotificationEmailDispatcher, NotificationEmailDispatcher>();
builder.Services.AddScoped<INotificationRealtimeSender, SignalRNotificationSender>();
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IProjectRepository, ProjectRepository>();
builder.Services.AddScoped<IProjectManagementService, ProjectManagementService>();
builder.Services.AddScoped<IProjectLookupService, ProjectLookupService>();
builder.Services.AddScoped<IUserLookupService, UserLookupService>();
builder.Services.AddScoped<IUserSkillService, UserLookupService>();
builder.Services.AddValidatorsFromAssemblyContaining<CreateIssueDtoValidator>();
builder.Services.AddScoped<IIssueRepository, IssueRepository>();
builder.Services.AddScoped<IIssueTrackingService, IssueTrackingService>();
builder.Services.AddScoped<IssueHierarchyLoader>();
builder.Services.AddScoped<IssueHistoryRecorder>();
builder.Services.AddScoped<IIssueHistoryService, IssueHistoryService>();
builder.Services.AddScoped<IIssueHierarchyService, IssueHierarchyService>();
builder.Services.AddScoped<IssueContractService>();
builder.Services.AddScoped<ICollaborationRepository, CollaborationRepository>();
builder.Services.AddScoped<IIssueCollaborationService, IssueCollaborationService>();
builder.Services.AddScoped<ILabelLinkRepository, LabelLinkRepository>();
builder.Services.AddScoped<IIssueLabelLinkService, IssueLabelLinkService>();
builder.Services.AddScoped<IIssueNotifier, IssueNotificationAdapter>();
builder.Services.AddScoped<ISkillCatalogReader, SkillCatalogAdapter>();
builder.Services.AddScoped<IRequirementRepository, RequirementRepository>();
builder.Services.AddScoped<IReleaseLinkRepository, ReleaseLinkRepository>();
builder.Services.AddScoped<IDataOpsRepository, DataOpsRepository>();
builder.Services.AddScoped<IDatasetService, DatasetService>();
builder.Services.AddScoped<IDataCleaningService, DataCleaningService>();
builder.Services.AddScoped<IDatasetReviewService, DatasetReviewService>();
builder.Services.AddScoped<IWorkflowValidationService, PlanningWorkflowValidationService>();
builder.Services.AddScoped<IProjectReleaseLookupService, PlanningReleaseLookupService>();
builder.Services.AddScoped<IIssueReleaseService, IssueReleaseService>();
builder.Services.AddScoped<IIssueTransitionService, IssueTransitionService>();
// IssueReleaseService không đăng ký: cần IProjectReleaseLookupService thật của Planning; IssueReleaseController tự dựng khi có.
builder.Services.AddScoped<IssueRequirementService>();
builder.Services.AddScoped<IIssueRequirementService>(services => services.GetRequiredService<IssueRequirementService>());
builder.Services.AddScoped<ProjectMgmt.IssueTracking.Contracts.IIssueSkillService>(services => services.GetRequiredService<IssueRequirementService>());
// IssueTransitionService không đăng ký: cần IWorkflowValidationService thật của Planning (ValidateOnBuild sẽ chặn khởi động).
// IssuesController tự dựng service khi contract đó có trong DI.
var attachmentOpts = builder.Configuration.GetSection(AttachmentOptions.SectionName).Get<AttachmentOptions>() ?? new AttachmentOptions();
attachmentOpts.MaxFileSizeBytes = Math.Max(attachmentOpts.MaxFileSizeBytes, 100 * 1024 * 1024);
// Cho phép tất cả các loại file (tài liệu, ảnh, mã nguồn .cs, .hs, video, v.v.) trừ danh sách mã độc BlockedExtensions
attachmentOpts.AllowedExtensions = ["*"];
builder.Services.AddSingleton(attachmentOpts);

var attachmentsHubPath = Path.Combine(builder.Environment.ContentRootPath, "Attachments_Hub");
Directory.CreateDirectory(attachmentsHubPath);
builder.Services.AddSingleton<IAttachmentStorage>(_ => new DeliveryIntelligence.Infrastructure.Services.LocalAttachmentStorage(attachmentsHubPath));
builder.Services.AddScoped<ProjectMgmt.IssueTracking.Contracts.IIssueReadService>(services => services.GetRequiredService<IssueContractService>());
builder.Services.AddScoped<ProjectMgmt.IssueTracking.Contracts.IIssueSprintService>(services => services.GetRequiredService<IssueContractService>());
// IIssueCreationService chưa đăng ký: cần IIssueNumberGenerator thật từ Planning.

// --- AI Core Configuration & Resilience Services (Milestone M1 & M2) ---
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection("Ai"));
builder.Services.Configure<RedisOptions>(builder.Configuration.GetSection("Redis"));
builder.Services.Configure<QdrantOptions>(builder.Configuration.GetSection("Qdrant"));
builder.Services.Configure<LangfuseOptions>(builder.Configuration.GetSection("Langfuse"));

// --- RAG trên Spec Hub: URL, model, tham số đọc từ section "Rag" (appsettings*.json), key từ user-secrets/biến môi trường ---
builder.Services.Configure<RagOptions>(builder.Configuration.GetSection(RagOptions.SectionName));
builder.Services.PostConfigure<RagOptions>(rag =>
{
    // Thử nghiệm với OpenAI: chưa đặt Rag:*:ApiKey thì dùng key Ai:OpenAi:ApiKey đã cấu hình cho phần chat.
    var openAiKey = builder.Configuration["Ai:OpenAi:ApiKey"];
    foreach (var endpoint in new[] { rag.Embedding, rag.Vision })
    {
        if (string.IsNullOrWhiteSpace(endpoint.ApiKey) && string.Equals(endpoint.Provider, "OpenAi", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(openAiKey) && !openAiKey.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
        {
            endpoint.ApiKey = openAiKey;
        }
    }
});
builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RagOptions>>().Value);
builder.Services.AddHttpClient("RagClient", client => client.Timeout = Timeout.InfiniteTimeSpan); // timeout theo Rag:*:TimeoutSeconds
builder.Services.AddScoped<IEmbeddingClient>(sp => new OpenAiCompatibleEmbeddingClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("RagClient"), sp.GetRequiredService<RagOptions>().Embedding));
builder.Services.AddScoped<IImageTextReader>(sp => new OpenAiCompatibleVisionClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("RagClient"), sp.GetRequiredService<RagOptions>().Vision));
builder.Services.AddScoped<DocumentChunkStore>();
builder.Services.AddScoped<RagSearchService>();
builder.Services.AddScoped<SpecDocumentIndexer>();
builder.Services.AddHostedService<RagIndexingBackgroundService>();

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<MemoryStateStagingService>();
builder.Services.AddScoped<IStateStagingService>(sp =>
{
    var memory = sp.GetRequiredService<MemoryStateStagingService>();
    var redisOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RedisOptions>>();
    var primary = sp.GetService<IExternalStagingProvider>();
    var logger = sp.GetService<ILogger<ResilientStateStagingService>>();
    return new ResilientStateStagingService(memory, redisOptions, primary, logger);
});
// Tìm kiếm ngữ nghĩa qua bảng AiDocumentChunk khi RAG đã cấu hình; chưa cấu hình hoặc API lỗi thì tìm theo từ khóa.
builder.Services.AddScoped<IVectorSearchService>(sp => new ResilientVectorSearchService(
    sp.GetRequiredService<IExternalVectorSearchProvider>(),
    sp.GetRequiredService<ISpecKeywordFallbackProvider>(),
    circuitBreaker: null,
    qdrantEnabled: sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RagOptions>>().Value.IsSearchReady
        || sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<QdrantOptions>>().Value.Enabled,
    timeout: TimeSpan.FromSeconds(Math.Max(5, builder.Configuration.GetValue<int?>("Rag:Embedding:TimeoutSeconds") ?? 30)),
    logger: sp.GetService<ILogger<ResilientVectorSearchService>>()));
builder.Services.AddScoped<IAiTraceService, ResilientTraceService>();

// --- AI Model Client & External Providers (Milestone M2) ---
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("AiClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(300);
});
builder.Services.AddScoped<IAiModelClient, MultiProviderAiModelClient>();
// Đăng ký Singleton cho Redis Staging Provider để ConnectionMultiplexer dùng chung toàn ứng dụng, tránh socket exhaustion
builder.Services.AddSingleton<IExternalStagingProvider, StackExchangeRedisStagingProvider>();
builder.Services.AddScoped<QdrantVectorSearchProvider>();
builder.Services.AddScoped<MySqlVectorSearchProvider>();
builder.Services.AddScoped<IExternalVectorSearchProvider>(sp =>
    sp.GetRequiredService<RagOptions>().IsSearchReady
        ? sp.GetRequiredService<MySqlVectorSearchProvider>()
        : sp.GetRequiredService<QdrantVectorSearchProvider>());
builder.Services.AddScoped<IExternalTraceExporter, LangfuseTraceExporter>();
builder.Services.AddScoped<ISpecKeywordFallbackProvider, SpecHubKeywordFallbackProvider>();

// --- In-Process MCP Tool Classes & Registry (Milestone M2) ---
builder.Services.AddScoped<SpecHubTools>();
builder.Services.AddScoped<BacklogTools>();
builder.Services.AddScoped<SprintTools>();
builder.Services.AddScoped<TeamTools>();
builder.Services.AddScoped<PlanningTools>();
builder.Services.AddScoped<IMcpToolRegistry, McpToolRegistry>();

// --- Document Text Extractor & Sprint Decomposition Pipeline (Milestone M2 & M3) ---
builder.Services.AddSingleton<IAiTokenUsageTracker, AiTokenUsageTracker>();
builder.Services.AddSingleton<IPromptTemplateService, PromptTemplateService>();
builder.Services.AddSingleton<Planning.Application.Prioritization.IBwmWeightSolver, Planning.Application.Prioritization.BwmWeightSolver>();
builder.Services.AddSingleton<Planning.Application.Prioritization.ITopsisTaskRanker, Planning.Application.Prioritization.TopsisTaskRanker>();
builder.Services.AddScoped<IProjectPrioritizationService, ProjectPrioritizationService>();
builder.Services.AddSingleton<Planning.Application.Allocation.IGroundedSuitabilityScorer, Planning.Application.Allocation.GroundedSuitabilityScorer>();
builder.Services.AddSingleton<Planning.Application.Allocation.ICpSatSprintAllocationSolver, Planning.Application.Allocation.CpSatSprintAllocationSolver>();
builder.Services.AddScoped<ISprintAllocationService, SprintAllocationService>();
builder.Services.AddSingleton<Planning.Application.Estimation.IHybridStoryPointEstimator, Planning.Application.Estimation.HybridStoryPointEstimator>();
builder.Services.AddScoped<IStoryPointEstimationService, StoryPointEstimationService>();
builder.Services.AddScoped<IAiDocumentTextExtractor, AiDocumentTextExtractor>();
builder.Services.AddScoped<IAiConversationSessionStore, AiConversationSessionStore>();
builder.Services.AddScoped<IAiSprintDecompositionService, AiSprintDecompositionService>();
builder.Services.AddScoped<IAiSprintCommitCoordinator, AiSprintCommitCoordinator>();
builder.Services.AddScoped<IAiTaskQuickActionService, AiTaskQuickActionService>();

var app = builder.Build();

if (isMcpStdioMode)
{
    await McpStdioServer.RunAsync(app.Services, app.Configuration);
    return;
}

if (!builder.Configuration.GetValue<bool>("LocalDevelopment:SkipStartupSeed"))
using (var scope = app.Services.CreateScope())
{
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<IdentityExperienceDbContext>();
        var skillServices = scope.ServiceProvider.GetRequiredService<ISkillServices>();
        var roleServices = scope.ServiceProvider.GetRequiredService<IRoleServices>();

        var catalog = await skillServices.GetCatalogAsync(null, null);
        if (catalog.Items is null || catalog.Items.Count < 3)
        {
            await skillServices.CreateCatalogSkillAsync(new IdentityExperience.Application.Dto.SkillDto { Code = "CSHARP_DOTNET", Name = "C# / .NET", Category = "Backend", IsActive = true });
            await skillServices.CreateCatalogSkillAsync(new IdentityExperience.Application.Dto.SkillDto { Code = "ANGULAR_TS", Name = "Angular / TypeScript", Category = "Frontend", IsActive = true });
            await skillServices.CreateCatalogSkillAsync(new IdentityExperience.Application.Dto.SkillDto { Code = "MYSQL_DB", Name = "MySQL / Database", Category = "Database", IsActive = true });
        }

        var adminUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == "hoanghaihau989@gmail.com");
        var sysAdminRole = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Name == "Admin" || r.Name == "SystemAdmin" || r.Scope == "System");
        if (adminUser is not null && sysAdminRole is not null)
        {
            var hasRole = await db.UserRoles.AnyAsync(ur => ur.UserId == adminUser.Id && ur.RoleId == sysAdminRole.Id && ur.ScopeType == "System");
            if (!hasRole)
            {
                db.UserRoles.Add(new IdentityExperience.Domain.Entities.UserRole
                {
                    Id = Guid.NewGuid(),
                    UserId = adminUser.Id,
                    RoleId = sysAdminRole.Id,
                    ScopeType = "System",
                    ScopeId = null,
                    GrantedBy = adminUser.Id
                });
                await db.SaveChangesAsync();
            }

            var allPerms = await db.Permissions.AsNoTracking().Select(p => p.Id).ToListAsync();
            var existingRolePerms = await db.RolePermissions.AsNoTracking().Where(rp => rp.RoleId == sysAdminRole.Id).Select(rp => rp.PermissionId).ToListAsync();
            var missingPerms = allPerms.Except(existingRolePerms).ToList();
            if (missingPerms.Count > 0)
            {
                foreach (var permId in missingPerms)
                {
                    db.RolePermissions.Add(new IdentityExperience.Domain.Entities.RolePermission
                    {
                        RoleId = sysAdminRole.Id,
                        PermissionId = permId
                    });
                }
                await db.SaveChangesAsync();
            }
        }

        try
        {
            var planningDb = scope.ServiceProvider.GetRequiredService<Planning.Infrastructure.PlanningDbContext>();
            await planningDb.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS SprintMessage (
    Id char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
    SprintId char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
    UserId char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
    Content text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
    CreatedAt datetime(6) NOT NULL,
    UpdatedAt datetime(6) NULL,
    IsDeleted tinyint(1) NOT NULL DEFAULT 0,
    PRIMARY KEY (Id),
    KEY IX_SprintMessage_SprintId (SprintId),
    KEY IX_SprintMessage_UserId (UserId)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not ensure SprintMessage table exists");
        }

        // Đã tắt tự động seed tài khoản test khi khởi động để tránh chèn thành viên và dữ liệu mẫu vào tổ chức/dự án thật.
    }
    catch
    {
        // Ignore seed errors on startup
    }
}

if (app.Environment.IsDevelopment() || app.Environment.IsStaging())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "ProjectMgmt API v1");
        options.RoutePrefix = "swagger";
        options.DocumentTitle = "ProjectMgmt API - Swagger";
    });
}

if (!app.Environment.IsDevelopment() && !app.Environment.IsStaging())
{
    app.UseHttpsRedirection();
}

app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
});

var frontendIndexPath = Path.Combine(app.Environment.WebRootPath ?? string.Empty, "index.html");
var hasFrontendArtifact = File.Exists(frontendIndexPath);
var avatarDirectory = Path.Combine(app.Environment.ContentRootPath, "Assets", "avatars");
try { Directory.CreateDirectory(avatarDirectory); } catch { /* Ignore if directory exists or restricted */ }
try { Directory.CreateDirectory(Path.Combine(app.Environment.ContentRootPath, "Spec_Hub")); } catch { /* Ignore */ }
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(avatarDirectory),
    RequestPath = "/assets/avatars"
});
if (hasFrontendArtifact)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.UseCors("Frontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapHub<NotificationHub>("/hubs/notifications");
app.MapHealthChecks("/health").AllowAnonymous();
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }))
    .AllowAnonymous();

if (hasFrontendArtifact)
{
    app.MapFallback(async context =>
    {
        var path = context.Request.Path;
        var isBackendPath = path.StartsWithSegments("/api")
            || path.StartsWithSegments("/health")
            || path.StartsWithSegments("/swagger")
            || path.StartsWithSegments("/hubs");

        if (!HttpMethods.IsGet(context.Request.Method) || isBackendPath)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(frontendIndexPath);
    }).AllowAnonymous();
}

app.Run();

public partial class Program;
