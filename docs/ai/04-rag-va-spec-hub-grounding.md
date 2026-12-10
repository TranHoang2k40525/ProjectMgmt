# CHUYÊN ĐỀ 4: CƠ CHẾ RAG & GROUNDING VỚI KHO TÀI LIỆU ĐẶC TẢ SPEC HUB

---

## 1. Khái niệm RAG & Giải quyết Triệt để Ảo giác (Hallucination)

### 1.1. Hiện tượng Ảo giác trong Mô hình Ngôn ngữ Lớn (LLM)
Khi yêu cầu một mô hình AI thông thường (Zero-shot Prompting) lập kế hoạch cho một Sprint, AI thường mắc phải các lỗi nghiêm trọng:
- Tự "bịa" ra các thư viện công nghệ không có trong dự án (ví dụ: dự án dùng Angular và .NET 10, nhưng AI lại sinh task cấu hình React và Django).
- Đặt tiêu chí nghiệm thu chung chung, không gắn liền với các ràng buộc bảo mật hay quy tắc nghiệp vụ nội bộ của tổ chức.
- Không biết được tiến độ thực tế: việc nào đã làm ở Sprint trước, việc nào còn dở dang.

### 1.2. Giải pháp RAG (Retrieval-Augmented Generation)
**RAG (Tạo sinh có Tăng cường Truy xuất)** là kỹ thuật kết hợp giữa:
1. **Truy xuất thông tin (Information Retrieval)**: Tìm kiếm các đoạn tài liệu đặc tả thực tế (SRS, BRD, ghi chú cuộc họp, bảng phân công) từ kho lưu trữ dự án.
2. **Tăng cường ngữ cảnh (Augmented Context)**: Nạp các đoạn trích này vào câu lệnh chỉ đạo (System/User Prompt) của AI.
3. **Tạo sinh có căn cứ (Grounded Generation)**: Buộc mô hình AI chỉ được phép lập luận và phân rã công việc dựa trên các sự thật đã được kiểm chứng.

```mermaid
flowchart LR
    Doc["Kho Tài liệu Đặc tả Kỹ thuật\n(Đa dạng định dạng tệp lưu trữ)"] --> Extractor["Bộ Trích xuất Văn bản Đa Định dạng\n(Bóc tách cấu trúc nội dung và bảng)"]
    MeetingNotes["Ghi chú Cuộc họp & Yêu cầu Người dùng\n(Văn bản dán trực tiếp hoặc tải lên)"] --> Extractor
    
    Extractor --> VectorStore["Cơ chế Tìm kiếm Ngữ nghĩa & Toàn văn\n(Tra cứu theo độ tương đồng và từ khóa)"]
    VectorStore --> ContextPrompt["Ngữ cảnh Thực tế Đã Xác thực\n(Đầy đủ trích dẫn nguồn gốc tài liệu)"]
    ContextPrompt --> LLM["Mô hình Trí tuệ Nhân tạo Suy luận\n(Phân tích và đối chiếu yêu cầu)"]
    LLM --> VerifiedTasks["Mục tiêu, Danh mục Công việc\n(Đính kèm trích dẫn tài liệu 100%)"]
```

---

## 2. Bộ Trích xuất Văn bản Vạn năng (AiDocumentTextExtractor)

Để phục vụ RAG đa định dạng, lớp [`AiDocumentTextExtractor.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/AiDocumentTextExtractor.cs) xử lý bóc tách nội dung từ tất cả các định dạng tài liệu phổ biến trong môi trường doanh nghiệp:

### 2.1. Sơ đồ Xử lý Đa Định dạng

```mermaid
flowchart TD
    InputFile["Tệp tải lên hoặc Luồng dữ liệu"] --> CheckSize{"Kiểm tra kích thước tệp quy định"}
    CheckSize -- "Vượt ngưỡng an toàn" --> ErrSize["Báo lỗi dung lượng vượt giới hạn"]
    CheckSize -- "Hợp lệ" --> DetectExt{"Phân loại Định dạng Tài liệu"}

    DetectExt -- "Tài liệu Văn bản Soạn thảo" --> ParseDocx["XỬ LÝ VĂN BẢN SOẠN THẢO\n- Phân tích cấu trúc đoạn văn bản và tiêu đề\n- Chuyển đổi bảng biểu thành dạng cột có cấu trúc"]
    
    DetectExt -- "Bảng tính Dữ liệu" --> ParseXlsx["XỬ LÝ BẢNG TÍNH DỮ LIỆU\n- Đọc danh mục dữ liệu ô và chuỗi dùng chung\n- Chuyển đổi bảng biểu thành dữ liệu hàng và cột có cấu trúc"]

    DetectExt -- "Tài liệu Kỹ thuật Định dạng Cố định" --> ParsePdf["XỬ LÝ TÀI LIỆU ĐỊNH DẠNG CỐ ĐỊNH\n- Quét các khối luồng nội dung tài liệu\n- Giải mã và bóc tách các dòng văn bản kỹ thuật"]

    DetectExt -- "Văn bản Thuần & Cấu trúc Mở" --> ParseText["XỬ LÝ VĂN BẢN CẤU TRÚC MỞ\n- Đọc chuẩn mã hóa quốc tế\n- Giữ nguyên cấu trúc phân cấp tiêu đề và danh mục"]

    ParseDocx --> Combine["Hợp nhất với Yêu cầu và Ghi chú cuộc họp"]
    ParseXlsx --> Combine
    ParsePdf --> Combine
    ParseText --> Combine

    Combine --> FinalText["Ngữ cảnh Hoàn chỉnh\n(Đưa vào Động cơ Phân rã Kế hoạch)"]
```

### 2.2. Điểm đặc sắc trong Kỹ thuật Trích xuất:
- **Xử lý tài liệu Word không phụ thuộc Office COM**: Sử dụng thư viện gốc `System.IO.Compression` và LINQ to XML (`System.Xml.Linq`), chạy mượt mà trên cả Linux container và Windows Server mà không cần cài đặt Microsoft Office.
- **Bảo toàn bảng biểu Excel**: Biến các sheet phân công nhân sự, ma trận trách nhiệm RACI thành văn bản có định dạng `Cột A | Cột B | Cột C`, giúp AI hiểu chính xác mối quan hệ giữa người làm và đầu việc.
- **An toàn bộ nhớ**: Giới hạn cứng 30MB và cơ chế stream một chiều ngăn chặn tấn công từ chối dịch vụ (Zip Bomb / OOM Denial of Service).

---

## 3. Kiến trúc Spec Hub & Giao thức Truy vấn MCP

Kho tài liệu đặc tả **Spec Hub** là "kho lưu trữ tri thức" của dự án. Lớp [`SpecHubTools.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/McpServers/SpecHubTools.cs) cung cấp 3 công cụ chuẩn MCP:

1. `spec_hub_list_documents(projectId)`: Quét toàn bộ cây thư mục tài liệu đặc tả của dự án.
2. `spec_hub_read_document(documentId)`: Đọc toàn văn nội dung một tài liệu đã chọn kèm tiêu chí nghiệm thu.
3. `spec_hub_search(projectId, keyword, topK?)`: Tìm kiếm ngữ nghĩa theo đoạn (`AiDocumentChunk` + Cosine Similarity, mặc định `topK = 5`, tối đa `20`), trả kèm tên tài liệu, đề mục, số trang và điểm tương đồng; tự động chuyển về tìm theo từ khóa khi RAG chưa cấu hình hoặc lỗi kết nối.

### Cơ chế Vector Search Kép (MySQL RAG Chunks / Qdrant) và Fallback:
- **Lưu trữ Vector Chunk trực tiếp trong MySQL (`AiDocumentChunk` + `SpecDocumentIndexer`)**: Khi cấu hình `Rag:Enabled = true` và có khóa API thật (với provider `OpenAi`, `RagOptions.IsConfigured` bắt buộc có `ApiKey` hợp lệ khác chuỗi mẫu `YOUR_...`; provider nội bộ như Ollama cho phép bỏ trống key), dịch vụ nền [`RagIndexingBackgroundService.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Rag/RagIndexingBackgroundService.cs) tự động chia đoạn văn bản (`TextChunker`), trích xuất chữ từ PDF (`PdfPig`), ảnh (`OpenAiCompatibleVisionClient`) và lưu vector nhúng vào bảng `AiDocumentChunk` để truy vấn thông qua [`MySqlVectorSearchProvider.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Rag/MySqlVectorSearchProvider.cs) và API quản trị [`SpecHubRagController.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Controllers/SpecHubRagController.cs) (`GET status`, `POST reindex`, `POST search`).
- **Tích hợp Qdrant tùy chọn (`Qdrant:Enabled = true`)**: Khi chưa bật MySQL RAG nhưng bật Qdrant, hệ thống chuyển sang [`QdrantVectorSearchProvider.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Adapters/QdrantVectorSearchProvider.cs) thông qua điều phối trong [`Program.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Program.cs).
- **Fallback Từ khóa Không Gián đoạn**: Khi cả hai vector provider chưa sẵn sàng hoặc hết thời gian chờ, [`SpecHubKeywordFallbackProvider.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Adapters/SpecHubKeywordFallbackProvider.cs) tự động tìm kiếm toàn văn theo từ khóa trong SQL, đảm bảo hệ thống hoạt động ổn định trong mọi điều kiện triển khai.

### 3.1. Các Tài liệu Mẫu Chuẩn Mực trong Spec Hub:
- [`SRS-Quan-Ly-Sprint-Va-Kanban-Realtime.md`](file:///c:/Users/hoang/Downloads/ProjectMgmt/docs/cam-nang-du-an/SRS-Quan-Ly-Sprint-Va-Kanban-Realtime.md): Bản đặc tả yêu cầu phần mềm toàn diện về quản lý Sprint, phân rã công việc tự động, bảng Kanban kéo thả thời gian thực qua SignalR và cơ chế cảnh báo quá hạn.
- [`BRD-Phan-Quyen-Va-Bao-Mat-Enterprise.md`](file:///c:/Users/hoang/Downloads/ProjectMgmt/docs/cam-nang-du-an/BRD-Phan-Quyen-Va-Bao-Mat-Enterprise.md): Bản đặc tả yêu cầu nghiệp vụ về mô hình phân quyền phân cấp từ trên xuống (Chủ tổ chức -> Giám đốc dự án -> Scrum Master -> Developer/QA) và tiêu chuẩn an toàn thông tin Zero-Secret-Leakage.

---

## 4. Cơ chế Trích dẫn Nguồn gốc (Citation Grounding) & Trải nghiệm Người dùng

Mỗi Task và Subtask do AI sinh ra chỉ đính kèm thuộc tính `documentCitations` khi trích dẫn đúng tài liệu văn bản đặc tả thực tế đã đọc từ Spec Hub (tự động lọc bỏ tệp ảnh/sơ đồ `.svg`, `.drawio`, `.png` và ưu tiên theo thứ hạng kết quả `spec_hub_search` RAG; tuyệt đối không tự bịa `"Mục Phần II"` khi mô hình không viện dẫn tệp hợp lệ):
- Ví dụ: `Dac-Ta-He-Thong.docx - Mục 2.1: Luồng xác thực JWT và phân quyền`
- Ví dụ: `Bản đặc tả về quản lý dự án.txt - Mục 2`
- Ví dụ: `Ghi chú cuộc họp đã nạp - Mục 1: Yêu cầu chính`

```mermaid
sequenceDiagram
    actor User as Người điều phối (Scrum Master / PM)
    participant UI as Giao diện Hội thoại Phân rã Kế hoạch
    participant Drawer as Ngăn kéo Xem trước Tài liệu
    participant Hub as Trang Quản trị Tài liệu Đặc tả

    User->>UI: Nhấp vào nguồn trích dẫn bên trong ngăn kéo chi tiết công việc
    UI->>Drawer: Mở ngăn kéo nội tuyến từ cạnh phải màn hình
    Drawer->>Drawer: Tìm kiếm chính xác tệp tin và dòng đề mục được trích dẫn
    Drawer->>Drawer: Tự động cuộn mượt và đánh dấu nổi bật phân đoạn trích dẫn
    Note over UI,Drawer: Cuộc hội thoại và kết quả phân rã ở bên trái vẫn giữ nguyên trạng thái
    
    alt Người dùng muốn tiếp tục rà soát kế hoạch
        User->>Drawer: Xác nhận quay lại giao diện phân rã
        Drawer-->>UI: Đóng ngăn kéo, tiêu điểm trở về bảng phân rã
    else Người dùng muốn chuyển sang xem toàn văn tài liệu
        User->>Drawer: Xác nhận mở toàn văn tài liệu
        Drawer->>Hub: Điều hướng trực tiếp đến vị trí phân đoạn trích dẫn (mở thư mục cha và cuộn tâm)
    end
```

### Lợi ích Trải nghiệm Vượt trội & Thuật toán Xử lý Chính xác:
1. **Thuật toán Tìm kiếm Hai Lớp (Two-Pass Exact-First Traversal)**:
   - **Lớp 1 (Exact Match)**: Quét đệ quy toàn bộ cây thư mục để tìm tệp tin khớp chính xác tên tệp (có hoặc không có phần mở rộng như `.md`, `.txt`, `.docx`, `.xlsx`, `.pdf`). Thuật toán ngăn chặn triệt để hiện tượng tìm kiếm tham lam (greedy match) làm nhầm lẫn tệp tin gốc với các tệp tin chứa tên tương tự ở thư mục con.
   - **Lớp 2 (Partial Fallback)**: Chỉ kích hoạt khi toàn bộ cây thư mục không có tệp nào khớp chính xác, hỗ trợ tìm kiếm từ khóa nổi bật.
2. **Ưu tiên Khớp Dòng Tiêu đề (Deep Section Heading Prioritization)**:
   - Khi tìm kiếm đề mục (ví dụ: `Mục 2.1: Luồng xác thực`), hệ thống phân tích các dòng bắt đầu bằng ký tự tiêu đề Markdown (`#`, `##`, `###`) hoặc in đậm (`**`), tách biệt hoàn toàn với các từ xuất hiện ngẫu nhiên trong nội dung văn bản.
   - Nhờ đó, đề mục `# Phần II. Đặc tả chức năng và quy tắc nghiệp vụ` luôn được ưu tiên chọn tuyệt đối, tránh cuộn nhầm lên các câu văn chứa từ tương tự ở đầu tài liệu.
3. **Đánh dấu Trực quan & Cuộn Mượt Tọa độ Tâm (Smooth Centering & Mark Glow)**:
   - Vị trí trích dẫn được bọc thẻ đánh dấu `<mark id="spec-target-highlight" class="spec-highlight-mark">` với viền sáng vàng hổ phách và hiệu ứng phát quang động.
   - Hàm `scrollIntoView({ behavior: 'smooth', block: 'center' })` đưa phân đoạn trích dẫn vào chính giữa tầm mắt người dùng, loại bỏ hoàn toàn việc ước tính số dòng sai lệch.
4. **Mở rộng Thư mục Cha Tự động (Ancestor Folder Auto-Expansion)**:
   - Khi chuyển hướng sang trang Spec Hub toàn màn hình, hệ thống tự động thu thập danh sách toàn bộ thư mục cha và kích hoạt mở rộng trên cây thư mục, giúp người dùng nhận diện ngay phân cấp tài liệu.
5. **Bảo tồn Ngữ cảnh Ghi chú Phiên làm việc**:
   - Trường hợp trích dẫn bắt nguồn từ biên bản cuộc họp hoặc yêu cầu người dùng dán vào, ngăn kéo nội tuyến hiển thị văn bản ghi chú với đầy đủ tính năng tìm kiếm và cuộn mượt.

---

## 5. Hướng dẫn Thực nghiệm & Kiểm chứng RAG Grounding

### 5.1. Kiểm tra Độ trễ (Latency) & Trạng thái Công Cụ trên Giao diện
Khi AI bắt đầu suy luận, giao diện hiển thị danh sách các hành động với biểu tượng `check_circle` xanh lục chuẩn xác và thời gian thực thi (latency ms):
- `Tìm kiếm tài liệu đặc tả liên quan trong Spec Hub · 7ms`
- `Đọc phân đoạn tài liệu đặc tả: Cam-nang-ky-thuat.md · 14ms`
- `Đọc cấu hình Workflow, Độ ưu tiên, Loại việc và Nhãn đang áp dụng của dự án · 9ms`
- `Lấy danh sách các User Story và công việc đang có trong Backlog · 13ms`
- `Truy xuất vận tốc Scrum và các hạng mục dở dang · 37ms`
- `Phân tích kỹ năng và số giờ khả dụng của thành viên đội Scrum · 25ms`

### 5.2. Kiểm tra Tính Xác thực của Nguồn Trích dẫn & Điều Hướng Phân Đoạn
1. Tải lên hoặc tạo một tệp tài liệu đặc tả trong Spec Hub (ví dụ: `Cam-nang-ky-thuat.md` chứa đề mục `Phần II: Xử lý ngữ cảnh AI Engine`).
2. Gõ yêu cầu phân rã Sprint hoặc phân tích kế hoạch.
3. Quan sát kết quả đề xuất:
   - Danh sách đề xuất bên ngoài giữ giao diện gọn sạch (lược bỏ thẻ trích dẫn xanh trùng lặp trên dòng cha và việc con); khi bấm vào công việc cha hoặc việc con, ngăn kéo chi tiết hiển thị đầy đủ mục **Tài liệu căn cứ & Trích dẫn đặc tả** (việc con tự động thừa hưởng trích dẫn từ cha nếu chưa tách riêng).
   - Đối với các lượt hỏi đáp / tra cứu tài liệu trong khung chat (`project_qa`, ví dụ *"liệt kê các tài liệu đặc tả"*), mỗi lượt trả lời của Trợ Lý AI cũng tự động đính kèm khối nút **Tài liệu căn cứ & Đặc tả Spec Hub (`DocumentCitations`)** ngay dưới nội dung trả lời (định dạng Markdown sạch sẽ) để người dùng nhấn mở trực tiếp Drawer xem nội dung tài liệu y hệt như khi mở từ chi tiết công việc.
   - Nhấp vào nhãn trích dẫn: Drawer nội tuyến mở ra, thực thi bộ định vị phân đoạn 4 tầng (`locateBestSectionInContent`) kết hợp chuyển đổi hai chiều số Ả Rập $\leftrightarrow$ số La Mã (`1..15` $\leftrightarrow$ `I..XV`, ví dụ `"Mục 2"` tự động khớp `## 2. Bản đồ Cấu trúc Tài liệu`), so khớp không dấu tiếng Việt và chấm điểm từ khóa ngữ cảnh từ Task/Subtask/Câu hỏi (`resolveCitationContextHint`) để tô sáng chính xác dòng tiêu đề/đoạn trích dẫn và tự động cuộn mượt tới vị trí mục tiêu (kèm thanh ghim `Vị trí trích dẫn` cho phép nhấn nhảy lại tới vị trí bất kỳ lúc nào).
   - Nhấp vào nút "Mở trang Spec Hub": Trình duyệt mở tab Spec Hub với đầy đủ tham số `?docId=...&docName=...&section=...`. Hệ thống tự động mở tab tài liệu, cuộn mượt đến đề mục tương ứng và kích hoạt hiệu ứng viền vàng nổi bật.
   - Nhấp "Quay lại đoạn chat": Hệ thống quay trở lại giao diện phân rã Sprint nguyên vẹn.
   - Khi nhấn **Áp dụng vào Sprint** hoặc **Đẩy vào Kho Backlog**, `AiSprintCommitCoordinator` tự động gắn liên kết `SpecStoryLinks`, `AcceptanceCriteria`, `IssueRequiredSkills`, `IssueLabels`, vai trò việc con và lý do AI vào CSDL để ngăn kéo chi tiết trên **Backlog / Board** và trang chi tiết issue hiển thị đồng bộ y hệt (khử trùng lặp liên kết Spec và trích dẫn thô qua `spec-citation.util.ts`).

### 5.3. Cô lập Tri thức Phạm vi Dự án & Cơ chế Tự suy luận Phi khuôn mẫu (Project Isolation & Organic Reasoning)
1. **Cô lập Tri thức 100% theo ProjectId**:
   - Tất cả các công cụ MCP Spec Hub (`SearchRelevantSpecsAsync`, `ReadDocumentAsync`, `GetDocumentTree`) đều thực thi xác thực phạm vi dự án `ProjectScopeGuard.Validate(scope, project.OrgId, projectId)` và chỉ truy vấn các bản ghi `ProjectDocuments.Where(d => d.ProjectId == scope.ProjectId)`. Tuyệt đối không đọc hoặc trích xuất tài liệu từ các dự án khác.
2. **Nạp Cấu hình Thực tế Đang Áp dụng của Dự án vào Ngữ cảnh LLM (`ProjectActiveConfigResolver`)**:
   - Thay vì dùng giá trị mặc định cố định hoặc lấy trộn lẫn dữ liệu toàn cục, hệ thống gọi công cụ MCP `project_get_active_config` để nạp chính xác cấu hình đang áp dụng của dự án: quy trình `WorkflowStatuses` theo thứ tự cột `BoardColumns` kèm trạng thái khởi tạo (`IsInitial`), trạng thái hoàn tất (`IsDone`) và ma trận chuyển trạng thái `WorkflowTransitions`; bộ mức độ ưu tiên đang áp dụng (`Priorities` riêng của dự án nếu có, không trộn lẫn cấu hình mặc định `ProjectId == null`); phân loại `IssueTypes` (`Story`, `Task`, `Bug`, `Sub-task`, `Epic`) và danh sách nhãn `Labels`. Toàn bộ thông tin này được tiêm trực tiếp vào cả `SprintDecompositionSystemPrompt.md` và `SprintDecompositionUserPrompt.md`.
3. **Bộ giải mã Resilient JSON Parser & Bảo toàn Đề xuất Khi Lỗi (`FallbackReason`)**:
   - Hệ thống sử dụng bộ bóc tách JSON linh hoạt (`PropertyNameCaseInsensitive = true` và tự sửa JSON bị cắt ngọn `TryRepairTruncatedJson`), chấp nhận cả khóa camelCase/PascalCase và cả mảng chuỗi lẫn mảng đối tượng của việc con (`subtasks`), chuẩn hóa Story Points theo chuỗi Fibonacci và gán thành viên theo hồ sơ kỹ năng thực tế.
   - Khi thao tác **Làm lại toàn bộ (`RegenerateFullProposalAsync`)** gặp lỗi mô hình hoặc JSON không dùng được, hệ thống giữ nguyên hoàn toàn đề xuất hiện tại (kể cả trong Redis staging và lịch sử DB) và gắn `FallbackReason` để giao diện hiển thị thanh cảnh báo hổ phách (`ai-fallback-banner`) kèm nút **"Phân tích lại"** / **"Thử lại"** / **"Dừng"** thay vì ghi đè bằng bản mẫu giả.
4. **Cơ chế Dự phòng Không Gián đoạn (Zero-Downtime Fallback)**:
   - Hệ thống ưu tiên các mô hình độ trễ thấp và chuyển đổi tự động sang các candidate models khả dụng (`gemini-3-flash-preview`, `gemini-3.1-flash-lite-preview`, `gemini-3.5-flash`, `gemini-3.6-flash`) khi phát hiện tình trạng tải cao tạm thời (HTTP 503) từ nhà cung cấp AI.

---

## 6. Danh mục Tệp Mã Nguồn Tham Chiếu Chuyên Đề 4

| Thành phần | Vai trò kỹ thuật | Liên kết mã nguồn |
| :--- | :--- | :--- |
| **AiDocumentChunk & Rag Core** | Entity chunk vector MySQL, `TextChunker`, `VectorMath`, `DocumentChunkStore` | [`DocumentChunkStore.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Modules.DeliveryIntelligence/Infrastructure/Services/Rag/DocumentChunkStore.cs) |
| **SpecDocumentIndexer & Background** | Lập chỉ mục tự động tài liệu Spec Hub (hỗ trợ PDF `PdfPig` & OCR Vision) | [`SpecDocumentIndexer.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Rag/SpecDocumentIndexer.cs) |
| **MySqlVectorSearchProvider** | Cung cấp tìm kiếm vector ngữ nghĩa MySQL ưu tiên khi bật `Rag:Enabled` | [`MySqlVectorSearchProvider.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/Rag/MySqlVectorSearchProvider.cs) |
| **SpecHubRagController** | API `/spec-hub/rag/{status,reindex,search}` cho quản trị & tìm kiếm Spec Hub | [`SpecHubRagController.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Controllers/SpecHubRagController.cs) |
| **AiDocumentTextExtractor** | Trích xuất toàn văn từ Word, Excel, PDF, Markdown, Text | [`AiDocumentTextExtractor.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/AiDocumentTextExtractor.cs#L10-L120) |
| **SpecHubTools** | Các MCP tool tra cứu tài liệu đặc tả trong Spec Hub | [`SpecHubTools.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/McpServers/SpecHubTools.cs#L45-L100) |
| **ai-decompose-modal.html** | Template giao diện Drawer nội tuyến xem trước tài liệu trích dẫn | [`ai-decompose-modal.html`](file:///c:/Users/hoang/Downloads/ProjectMgmt/frontend/projectmgmt-web/src/app/features/backlog/components/ai-decompose-modal/ai-decompose-modal.html#L380-L450) |
| **ai-decompose-modal.ts** | Điều khiển mở/đóng drawer xem tài liệu, deep link sang Spec Hub | [`ai-decompose-modal.ts`](file:///c:/Users/hoang/Downloads/ProjectMgmt/frontend/projectmgmt-web/src/app/features/backlog/components/ai-decompose-modal/ai-decompose-modal.ts#L450-L520) |
| **AiSprintCommitCoordinator** | Lưu bền vững `SpecStoryLinks`, `AcceptanceCriteria`, `IssueLabels`, `IssueRequiredSkills`, vai trò việc con & lý do AI | [`AiSprintCommitCoordinator.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Services/Ai/AiSprintCommitCoordinator.cs) |
| **WorkItemsController** | Trả về `SpecLinks`, `RequiredSkills`, `DocumentCitations`, `SubtaskRole`, `AiRationale` cho Backlog/Detail UI | [`WorkItemsController.cs`](file:///c:/Users/hoang/Downloads/ProjectMgmt/ProjectMgmt.Solution/Controllers/WorkItemsController.cs) |
| **task-detail-drawer.ts** | Ngăn kéo chi tiết Backlog/Board đầy đủ thông tin công việc cha & việc con đồng bộ với đề xuất AI | [`task-detail-drawer.ts`](file:///c:/Users/hoang/Downloads/ProjectMgmt/frontend/projectmgmt-web/src/app/shared/components/task-detail-drawer/task-detail-drawer.ts) |
| **spec-citation.util.ts** | Tiện ích tách tên tài liệu & khử trùng lặp liên kết Spec Hub với trích dẫn thô | [`spec-citation.util.ts`](file:///c:/Users/hoang/Downloads/ProjectMgmt/frontend/projectmgmt-web/src/app/core/utils/spec-citation.util.ts) |
| **spec-hub-page.ts** | Đón nhận queryParams (docId, section) để cuộn đến đúng vị trí | [`spec-hub-page.ts`](file:///c:/Users/hoang/Downloads/ProjectMgmt/frontend/projectmgmt-web/src/app/features/spec-hub/spec-hub-page.ts#L35-L65) |

