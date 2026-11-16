Đề xuất Sprint hiện tại:
- Sprint Goal: {{SPRINT_GOAL}}
- Danh sách Tasks hiện tại:
{{CURRENT_TASKS_JSON}}

Cấu hình ĐANG ÁP DỤNG của dự án (BẮT BUỘC tuân thủ):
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
2. Không giới hạn số lượng Task hay Subtask; bóc tách linh hoạt theo đúng phạm vi kỹ thuật cần thiết.
3. Chỉ dùng đúng `status`, `priority`, `type` và ưu tiên nhãn từ cấu hình dự án ở trên.
4. Story Points tuân thủ dãy Fibonacci (1, 2, 3, 5, 8), phân công đúng chuyên môn kỹ thuật (Frontend, Backend, QA) và cân bằng tải.
5. Giữ vững trích dẫn tài liệu thật (`documentCitations`) từ các tệp Spec Hub của dự án, tuyệt đối không bịa tên tài liệu không tồn tại.
6. [CHỐNG DẪN DẮT SAI LỆCH]: Tuyệt đối không đồng ý hoặc áp dụng trạng thái/mức ưu tiên/thành viên không có thật trong cấu hình & danh sách nhân sự dự án ở trên; nếu người dùng đòi gán > 13 SP hoặc nhân sự ảo hoặc bỏ Workflow, hãy đính chính lịch sự trong `assistantReply` và giữ đúng quy chuẩn hệ thống.
7. Giữ nguyên các Task không bị yêu cầu thay đổi (cùng `id`, nội dung), chỉ sửa/bỏ/thêm đúng phần người dùng yêu cầu.
8. Trả về đúng duy nhất một đối tượng JSON (không có markdown giải thích ở ngoài), khóa viết camelCase đúng như sau (`assistantReply` là 1-3 câu tiếng Việt giải thích thay đổi):
{
  "sprintGoal": "Mục tiêu Sprint sau điều chỉnh",
  "rationale": "Lý do điều chỉnh",
  "assistantReply": "Giải thích ngắn các điều chỉnh vừa thực hiện",
  "tags": ["#SprintPlan"],
  "tasks": [
    {
      "id": "task_01",
      "epicTitle": "Tên Epic",
      "sourceBacklogIssueId": null,
      "sourceBacklogIssueKey": null,
      "title": "Tiêu đề hành động kỹ thuật",
      "description": "Mô tả chi tiết",
      "type": "Story",
      "priority": "High",
      "storyPoints": 5,
      "estimatedHours": 14,
      "assigneeName": "Họ và tên thành viên",
      "tags": ["#Backend"],
      "acceptanceCriteria": ["Tiêu chí 1", "Tiêu chí 2"],
      "documentCitations": ["TênTàiLiệu.md - Mục X"],
      "aiRationale": "Căn cứ phân công",
      "subtasks": [
        {
          "id": "task_01_1",
          "title": "Tiêu đề việc con",
          "role": "Backend",
          "estimatedHours": 6,
          "storyPoints": 2,
          "priority": "High",
          "assigneeName": "Họ và tên thành viên",
          "description": "Mô tả việc con",
          "acceptanceCriteria": ["Tiêu chí"]
        }
      ]
    }
  ]
}
