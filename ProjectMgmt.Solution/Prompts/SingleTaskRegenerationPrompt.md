Sprint Goal hiện tại: {{SPRINT_GOAL}}

Công việc hiện tại cần điều chỉnh:
- Tiêu đề: {{TASK_TITLE}}
- Loại công việc: {{TASK_TYPE}}
- Mô tả: {{TASK_DESCRIPTION}}
- Tiêu chí nghiệm thu: {{TASK_AC}}
- Điểm Story Points: {{TASK_SP}}
- Giờ ước tính: {{TASK_HOURS}}
- Người phụ trách hiện tại: {{TASK_ASSIGNEE}}

Cấu hình ĐANG ÁP DỤNG của dự án (BẮT BUỘC tuân thủ):
- Phương pháp vận hành: {{METHODOLOGY_GUIDANCE}}
- Quy trình Workflow: {{PROJECT_WORKFLOW_SUMMARY}} (Trạng thái khởi tạo mặc định: `{{PROJECT_INITIAL_STATUS}}`)
- Loại công việc (Issue Types): {{PROJECT_ISSUE_TYPES}}
- Mức độ ưu tiên (Priorities): {{PROJECT_PRIORITIES}}
- Nhãn dự án (Labels): {{PROJECT_LABELS}}

Năng lực đội ngũ dự án:
{{TEAM_CAPACITIES}}

Yêu cầu điều chỉnh từ người dùng:
"{{USER_FEEDBACK}}"

Chỉ đạo điều chỉnh cho Agent:
1. Cập nhật công việc này (Title, Description, Type, Priority, Status, AcceptanceCriteria, StoryPoints, EstimatedHours, AssigneeName, Tags, Subtasks) theo đúng cấu hình dự án ở trên.
2. Phân biệt rõ User Story (`Story` - nhu cầu người dùng) và `Task` (công việc thực thi kỹ thuật). Tiêu đề phải là câu hành động kỹ thuật chuẩn mực, không dùng văn phong AI sáo rỗng hay copy nguyên văn ghi chú thô.
3. Điểm Story Points tuân thủ Fibonacci (1, 2, 3, 5, 8); ước lượng `estimatedHours` phi tuyến theo nỗ lực kỹ thuật thực tế + buffer kiểm thử/bảo mật/upload (KHÔNG quy đổi máy móc `1 SP = 4h`).
4. Nếu công việc có độ phức tạp cao (>= 5 SP) hoặc là User Story cần triển khai nhiều tầng kỹ thuật, chia các việc con (`Subtasks`) cụ thể theo chuyên môn (Frontend, Backend, QA) — không nhồi DB+API+Auth+Upload vào chung một subtask 8h và không tạo task hành chính chung chung. Nếu là việc độc lập (1-3 SP), để `subtasks: []`.
5. Giữ nguyên hoặc cập nhật trích dẫn tài liệu thật (`documentCitations`) từ văn bản đặc tả Spec Hub; tuyệt đối không trích dẫn tệp ảnh/sơ đồ (`.svg`, `.png`, `.drawio`), không tự bịa `"Mục Phần II"` hay tên tệp không tồn tại.
6. [CHỐNG DẪN DẮT SAI LỆCH]: Chỉ dùng đúng `status`, `priority`, `type` thuộc cấu hình dự án ở trên, `storyPoints` thuộc Fibonacci (1, 2, 3, 5, 8, tối đa 13) và `assigneeName` có trong danh sách đội ngũ (nếu yêu cầu đưa nhân sự ảo hoặc thông số phi lý thì giữ người thật phù hợp / để trống).
7. Trả về đúng duy nhất định dạng JSON của một đối tượng Task.
