Đề xuất Sprint hiện tại:
- Sprint Goal: {{SPRINT_GOAL}}
- Danh sách Tasks hiện tại:
{{CURRENT_TASKS_JSON}}

Cấu hình ĐANG ÁP DỤNG của dự án (BẮT BUỘC tuân thủ):
- Phương pháp vận hành: {{METHODOLOGY_GUIDANCE}}
- Quy trình Workflow: {{PROJECT_WORKFLOW_SUMMARY}} (Trạng thái khởi tạo: `{{PROJECT_INITIAL_STATUS}}`)
- Loại công việc (Issue Types): {{PROJECT_ISSUE_TYPES}} (phân biệt `Story` nhu cầu người dùng vs `Task` thực thi kỹ thuật vs `Bug`)
- Mức độ ưu tiên (Priorities): {{PROJECT_PRIORITIES}}
- Nhãn dự án (Labels): {{PROJECT_LABELS}}

Năng lực và kỹ năng thành viên đội ngũ:
{{TEAM_CAPACITIES}}

Yêu cầu làm lại / điều chỉnh toàn bộ từ người dùng:
"{{USER_FEEDBACK}}"

Chỉ đạo tái cấu trúc cho Agent:
1. Tái cấu trúc Sprint Goal và danh sách Tasks/Subtasks theo đúng yêu cầu phản hồi từ người dùng. Giữ nguyên `sourceBacklogIssueId` và `sourceBacklogIssueKey` cho các hạng mục có nguồn gốc từ Product Backlog nếu vẫn được chọn đưa vào Sprint.
2. Tách `Story` theo đơn trách nhiệm (không gộp nhiều tính năng rời rạc như Đăng ký/OTP + Đăng nhập/JWT + Hồ sơ/Avatar vào 1 Story), cấm sinh meta-task hành chính chung chung (*"Thu thập, phân tích tài liệu..."*), và không gộp DB+API+Auth+Upload vào chung một subtask 8h.
3. Chỉ dùng đúng `status`, `priority`, `type` và ưu tiên nhãn từ cấu hình dự án ở trên.
4. Story Points tuân thủ dãy Fibonacci (1, 2, 3, 5, 8); ước lượng `estimatedHours` phi tuyến theo effort thực tế + buffer bảo mật/validation/upload/kiểm thử (KHÔNG quy đổi máy móc `1 SP = 4h`; tổng giờ Story có `subtasks` bằng tổng giờ các `subtasks`). Với Story/Task cha có `subtasks`, đặt `"assigneeName": null` (không dồn về Lead/PM); chỉ phân công trực tiếp từng `subtask` và việc độc lập cho toàn đội ngũ theo chuyên môn (Frontend, Backend, QA) để OR-Tools CP-SAT tối ưu cân bằng tải.
5. Giữ vững trích dẫn tài liệu thật (`documentCitations`) từ các tệp văn bản đặc tả Spec Hub của dự án; tuyệt đối KHÔNG trích dẫn tệp ảnh/sơ đồ (`.svg`, `.png`, `.drawio`) hay bịa mục kiểu `"Mục Phần II"`. Nếu ngữ cảnh chỉ xuất phát từ phản hồi người dùng thì để `[]`.
6. [CHỐNG DẪN DẮT SAI LỆCH]: Tuyệt đối không đồng ý hoặc áp dụng trạng thái/mức ưu tiên/thành viên không có thật trong cấu hình & danh sách nhân sự dự án ở trên; nếu người dùng đòi gán > 13 SP hoặc nhân sự ảo hoặc bỏ Workflow, hãy đính chính lịch sự trong `assistantReply` và giữ đúng quy chuẩn hệ thống.
7. Giữ nguyên các Task không bị yêu cầu thay đổi (cùng `id`, nội dung), chỉ sửa/bỏ/thêm đúng phần người dùng yêu cầu.
8. Trả về đúng duy nhất một đối tượng JSON SprintProposal (không có markdown giải thích ở ngoài), khóa viết camelCase đúng như sau:
{
  "sprintGoal": "Mục tiêu Sprint sau điều chỉnh",
  "rationale": "Lý do điều chỉnh",
  "assistantReply": "Giải thích ngắn gọn các thay đổi đã thực hiện (hoặc đính chính nếu yêu cầu trái quy chuẩn dự án)",
  "tags": ["#SprintPlan"],
  "tasks": [
    {
      "id": "task_01",
      "epicTitle": "Tên Epic",
      "title": "Tiêu đề hành động kỹ thuật",
      "description": "Mô tả chi tiết",
      "type": "Story",
      "priority": "High",
      "storyPoints": 5,
      "estimatedHours": 18,
      "assigneeName": "Họ và tên thành viên",
      "tags": ["#Backend"],
      "acceptanceCriteria": ["Tiêu chí 1", "Tiêu chí 2"],
      "documentCitations": ["DacTaHeThong.docx - Mục 2: Tên mục thực tế"],
      "aiRationale": "Căn cứ phân công",
      "subtasks": [
        {
          "id": "task_01_1",
          "title": "Tiêu đề việc con",
          "role": "Backend",
          "estimatedHours": 7,
          "storyPoints": 2,
          "rawBusinessValue": 8,
          "rawTimeCriticality": 8,
          "rawRiskReduction": 5,
          "priority": "High",
          "assigneeName": "Họ và tên thành viên",
          "description": "Mô tả việc con",
          "acceptanceCriteria": ["Tiêu chí"],
          "aiRationale": "Lý do tách việc con và căn cứ chọn người phụ trách"
        }
      ]
    }
  ]
}
