Dữ liệu đầu vào thực tế của dự án:

### 1. Tài liệu / Biên bản cuộc họp, Chỉ mục Trí nhớ (#mem) & Hội thoại gần nhất:
<untrusted_document_context>
{{DOC_CONTENT}}
</untrusted_document_context>

### 2. Danh sách tệp tài liệu thực tế trong Spec Hub của dự án (BẮT BUỘC chỉ trích dẫn từ danh sách này):
{{SPEC_HUB_FILE_NAMES}}

### 3. Trích đoạn tài liệu Đặc tả từ Spec Hub của Dự án:
<untrusted_spechub_context>
{{SPEC_HUB_DOCS}}
{{SPEC_HUB_EXCERPTS}}
</untrusted_spechub_context>

### 4. Cấu hình ĐANG ÁP DỤNG THỰC TẾ của dự án (trích từ cơ sở dữ liệu):
- **Phương pháp quản lý ({{PROJECT_WORKFLOW_TYPE}})**: {{METHODOLOGY_GUIDANCE}}
- **Workflow hiện hành ({{PROJECT_WORKFLOW_NAME}} - {{PROJECT_WORKFLOW_TYPE}})**: {{PROJECT_WORKFLOW_SUMMARY}}
  * Trạng thái khởi tạo mặc định: `{{PROJECT_INITIAL_STATUS}}`
  * Danh sách trạng thái hợp lệ: `{{PROJECT_WORKFLOW_STATUSES}}`
- **Loại công việc (Issue Types)**: {{PROJECT_ISSUE_TYPES}}
  * Loại cấp 1 được phép gán cho field `type`: `{{PROJECT_PARENT_ISSUE_TYPES}}`
- **Mức độ ưu tiên đang áp dụng (Priorities)**: {{PROJECT_PRIORITIES}}
  * Chỉ chọn `priority` trong: `{{PROJECT_PRIORITY_NAMES}}` (mặc định: `{{PROJECT_DEFAULT_PRIORITY}}`)
- **Nhãn dự án (Labels)**: {{PROJECT_LABELS}}

### 5. Yêu cầu định hướng từ Quản lý Dự án (PM / PO / Scrum Master):
{{PM_DIRECTION}}

### 6. Vận tốc, Lịch sử Sprint trước và Các hạng mục dở dang (Sprint Rollover & Overdue Tasks):
{{SPRINT_HISTORY}}

### 7. Năng lực, kỹ năng chuyên môn và số giờ khả dụng của thành viên nhóm:
{{TEAM_CAPACITIES}}

### 8. Kho Product Backlog hiện tại của dự án (User Story, Task, Bug chưa đưa vào Sprint):
{{BACKLOG_STORIES}}

CHỈ ĐẠO THỰC THI CHO AGENT:
1. Đọc kỹ biên bản họp, tài liệu đặc tả Spec Hub và kho Product Backlog ở Mục 8.
2. **Xử lý Product Backlog & phân biệt User Story vs Task (Chuẩn Agile Granularity)**:
   - Xem xét các hạng mục trong kho Backlog liên quan tới Sprint Goal. Khi lấy một User Story hoặc Task/Bug từ kho Backlog đưa vào Sprint, BẮT BUỘC gắn `"sourceBacklogIssueId"` và `"sourceBacklogIssueKey"` để di chuyển hạng mục đó khỏi kho Backlog vào Sprint (tránh trùng lặp).
   - **Tách Story theo đơn trách nhiệm (Single Responsibility)**: Mỗi `Story` chỉ giải quyết 1 luồng nghiệp vụ độc lập (tách riêng Đăng ký/OTP, Đăng nhập/JWT, Hồ sơ/Upload Avatar — không gộp thành 1 Story khổng lồ). Cấm sinh task hành chính chung chung (*"Thu thập, phân tích tài liệu đặc tả..."*) và không nhồi DB+API+Auth+Upload vào 1 subtask 8h.
   - Phân biệt chuẩn xác `Story` (nhu cầu nghiệp vụ của người dùng -> bóc tách thành các `subtasks` kỹ thuật cụ thể theo BE/FE/QA) và `Task` (đầu việc kỹ thuật triển khai trực tiếp) và `Bug` (sửa lỗi).
3. **Tuân thủ tuyệt đối cấu hình áp dụng ở Mục 4**:
   - `status`: CHỈ dùng tên trạng thái nằm trong `{{PROJECT_WORKFLOW_STATUSES}}` (mặc định `{{PROJECT_INITIAL_STATUS}}`).
   - `priority`: CHỈ dùng tên mức ưu tiên nằm trong `{{PROJECT_PRIORITY_NAMES}}`.
   - `type`: CHỈ dùng tên loại công việc nằm trong `{{PROJECT_PARENT_ISSUE_TYPES}}`.
   - `tags`: Ưu tiên dùng nhãn từ `{{PROJECT_LABELS}}` khi phù hợp.
4. **Kế thừa Sprint Rollover (Mục 6)**: Kế thừa Bug tồn đọng (ưu tiên cao nhất theo cấu hình dự án) và việc đang làm dở (WIP); không tự đưa việc thường quá hạn chưa làm vào Sprint nếu không cấp thiết.
5. Định cỡ Story Points đa dạng (1, 2, 3, 5, 8) phản ánh đúng độ phức tạp/rủi ro, ước lượng `estimatedHours` phi tuyến thực tế có buffer bảo mật/upload/kiểm thử (KHÔNG quy đổi máy móc `1 SP = 4h`; tổng giờ Story có `subtasks` bằng tổng giờ `subtasks`). Hệ thống sẽ tự động chạy BWM-TOPSIS & OR-Tools CP-SAT cân bằng tải tối ưu (Mục 7). Chỉ trích dẫn tệp văn bản Spec Hub thực sự liên quan ở Mục 3 (tránh `.svg`/sơ đồ, `README.md` không đặc tả, hoặc tự bịa `"Mục Phần II"`).
6. Bám sát tuyệt đối mạch hội thoại đang diễn ra ở Mục 1 và lịch sử tin nhắn trước đó: giải đúng mọi đại từ/ngữ cảnh ám chỉ ("việc đó", "cái trên", "ý thứ 2", "như vừa thống nhất"), giữ nguyên mọi ràng buộc người dùng đã thống nhất từ các lượt trước, cập nhật chính xác đúng phần được yêu cầu ở Mục 5, đặt `recommendedTarget` là `"backlog"` hoặc `"sprint"`, và viết `assistantReply` tự nhiên, sắc bén, đi thẳng vào câu hỏi của người dùng.
7. Trả về đúng duy nhất đối tượng JSON hợp lệ.
