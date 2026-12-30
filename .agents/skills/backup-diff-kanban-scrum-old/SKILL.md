---
name: backup-diff-kanban-scrum-old
description: Khôi phục mã nguồn ProjectMgmt về bản sao lưu trước khi nâng cấp khác biệt Kanban và Scrum (commit baa9785). Kích hoạt ngay khi người dùng gõ /backup-diff-kanban-scrum-old hoặc yêu cầu quay lại bản cũ.
---

# Khôi phục bản sao lưu trước khi phân tách Kanban & Scrum

Khi người dùng gọi `/backup-diff-kanban-scrum-old` hoặc yêu cầu khôi phục về trạng thái trước thay đổi Kanban/Scrum:

1. Kiểm tra `git status` để chắc chắn không làm mất dữ liệu cá nhân chưa theo dõi (`untracked`).
2. Chạy kịch bản khôi phục an toàn:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File "c:\Users\hoang\Downloads\ProjectMgmt\scripts\restore-backup-diff-kanban-scrum-old.ps1"
   ```
   *(Lệnh trên dùng `git restore --source=refs/tags/backup-diff-kanban-scrum-old --worktree` để đưa toàn bộ Backend, Frontend và Test về đúng commit `baa9785`, hoặc hỏi người dùng nếu muốn `git reset --hard refs/tags/backup-diff-kanban-scrum-old` hẳn nhánh hiện tại).*
3. Nếu cần biên dịch kiểm tra lại: chạy `npm run build` trong `frontend/projectmgmt-web` và `dotnet build` (tạo/xóa `app_offline.htm` trước/sau khi build Backend theo `GEMINI.md`).
4. Thông báo ngắn gọn cho người dùng các file đã được khôi phục về mốc `baa9785`.

