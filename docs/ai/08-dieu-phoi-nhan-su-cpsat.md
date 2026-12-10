# CHUYÊN ĐỀ 8: BÀI TOÁN ĐIỀU PHỐI NHÂN SỰ TỐI ƯU SPRINT (GOOGLE OR-TOOLS CP-SAT)
> **Nhánh Khoa học:** Vận trù học (Operations Research) — Constraint Programming kết hợp SAT Solver (`Google.OrTools.Sat`)  
> **Mục tiêu cốt lõi:** Tự động gán công việc tối ưu toàn cục cho đội ngũ thực thi trong Sprint/Backlog, cân bằng tải đỉnh Min-Max $L_{\max}$, giữ **0% vi phạm ràng buộc cứng** (kỹ năng, vai trò Viewer, giờ khả dụng, trần công việc) và sinh nhật ký phản chứng minh bạch (**Counterfactual Audit Log**).

---

## 1. Bối cảnh Bài toán & Lý do chọn OR-Tools CP-SAT

Trong giai đoạn **Sprint Planning**, Scrum Master / Project Lead thường mất rất nhiều thời gian để trả lời bài toán tổ hợp NP-hard: *Ai nên làm công việc nào để tổng giá trị phù hợp (ưu tiên, chuyên môn, ngữ cảnh lịch sử) là cao nhất mà không làm một kỹ sư giỏi bị quá tải 150% giờ công?*

Nếu dùng phương pháp **Tham lam (Greedy)** (lấy việc ưu tiên cao nhất gán cho người có điểm phù hợp cao nhất còn trống giờ):
- **Greedy Không Ràng Buộc (Naive Top-Score):** Đẩy toàn bộ các việc khó cho 1–2 Senior giỏi nhất, gây quá tải >100% quỹ giờ và có thể vi phạm kỹ năng bắt buộc.
- **Greedy Có Ràng Buộc (Constrained Greedy):** Không vượt quá giờ nhưng bị **kẹt cục bộ (Local Optimum)** — một kỹ sư đa năng (full-stack) lỡ nhận việc thuần Frontend từ sớm dẫn đến việc Backend phía sau không còn ai làm được và bị rớt khỏi Sprint dù tổng năng lực toàn nhóm vẫn dư.

Hệ thống áp dụng **Google OR-Tools CP-SAT** (*Constraint Programming - Satisfiability Solver*, liên tục dẫn đầu MiniZinc Challenge từ 2018 đến nay) để tìm **Nghiệm Tối ưu Toàn cục (Global Optimum)** trên không gian biến nhị phân $x_{i,j} \in \{0, 1\}$.

```mermaid
flowchart TD
    SRC_TASK["Danh sách Công việc Sprint hoặc Backlog\n(Kỹ năng bắt buộc, Story Points, Điểm P từ TOPSIS)"] --> MATRIX["Bộ Tính Điểm Phù Hợp Có Kiểm Chứng\n(Tính Skill Cosine, Rubric Ngữ Cảnh & Giờ Ước Lượng)"]
    SRC_MEM["Hồ sơ Nhân sự Thực tế\n(Kỹ năng, Vai trò, Giờ khả dụng, Vận tốc h/SP)"] --> MATRIX

    LLM["Mô Hình Ngôn Ngữ Lớn (Tùy Chọn)\n(Chấm Rubric Ngữ Cảnh 4 Mức)"] -.->|"Bắt buộc khớp ID lịch sử thật"| MATRIX
    MATRIX --> CPSAT["Bộ Giải Tối Ưu Tổ Hợp CP-SAT\n(5 Ràng Buộc Cứng & Cân Bằng Tải Min-Max)"]

    CPSAT --> PLAN["Kế Hoạch Phân Công Tối Ưu\n(Kèm Phản Chứng & Việc Dư Giữ Lại Backlog)"]
    CPSAT --> BASE["So Sánh Baseline Đối Chứng\n(Tham Lam Có Ràng Buộc & Tham Lam Không Kiểm Soát)"]

    PLAN --> REDIS["Vùng Đệm Nháp Phân Tán TTL 2 Giờ\n(Cho Phép Điều Chỉnh Nhân Sự & Ghi Lý Do)"]
    REDIS -->|"Xác Nhận Áp Dụng Đủ Quyền RBAC"| MYSQL["Kho Lưu Trữ Chính & Nhật Ký Kiểm Toán AI\n(Cập Nhật Người Phụ Trách & Phản Hồi Học Máy)"]
```

---

## 2. Mô hình Toán học Chính xác (Dùng cho Bảo vệ & Giải tay)

Cho tập gồm $M$ công việc $i \in \{1, \dots, M\}$ và $N$ thành viên $j \in \{1, \dots, N\}$.

### 2.1. Các Đại lượng Đầu vào & Điểm Phù hợp $W_{i,j}$
1. **Giờ công ước lượng theo vận tốc cá nhân:**
   $$h_{i,j} = \max\!\left(1,\; \lceil \max(0.5, SP_i) \times \max(0.5, v_j) \rceil\right)$$
   Trong đó $SP_i$ là `StoryPoints` của công việc $i$ (từ dữ liệu `Issue` hiện tại; Task 3 không can thiệp mô hình ước lượng SP của Task 2) và $v_j$ là vận tốc giờ/SP của thành viên $j$ (mặc định $2.0$ giờ/SP nếu nhân sự mới).
2. **Quỹ giờ khả dụng thực tế:**
   $$H_j^{\text{avail}} = \max\!\left(0,\; H_j^{\text{cap}} - H_j^{\text{active}}\right)$$
   với $H_j^{\text{cap}}$ lấy từ bảng năng lực Sprint (`SprintMemberCapacity`, mặc định 40 giờ) và $H_j^{\text{active}}$ là tổng giờ các công việc đang mở thành viên $j$ đang gánh.
3. **Điểm phù hợp đa thành phần trên thang $0..100$:**
   $$W_{i,j} = \alpha \cdot (100 \cdot P_i) + \beta \cdot S_{i,j} + \gamma \cdot C_{i,j}$$
   Mặc định chuẩn giải tay: $\alpha = 0.45$ (ưu tiên TOPSIS $P_i \in [0, 1]$ quy đổi thang $0..100$), $\beta = 0.35$ (độ khớp kỹ năng TF-IDF Cosine $S_{i,j} \in [0, 100]$), $\gamma = 0.20$ (độ liên kết ngữ cảnh lịch sử $C_{i,j} \in \{0, 30, 70, 100\}$), thỏa $\alpha + \beta + \gamma = 1.00$.

### 2.2. Biến Quyết định, Hàm Mục tiêu & 5 Ràng buộc Cứng
- **Biến quyết định nhị phân:** $x_{i,j} \in \{0, 1\}$ ($1$ nếu giao việc $i$ cho người $j$, $0$ nếu ngược lại).
- **Biến phụ nguyên tuyến tính hóa tải đỉnh:** $L_{\max} \in [0, 100] \cap \mathbb{Z}$ (% tải nặng nhất toàn nhóm).
- **Hàm mục tiêu tối đa hóa trên số nguyên Int64 (hệ số phóng đại 100 tránh sai số dấu phẩy động):**
  $$\max Z = \sum_{i=1}^{M}\sum_{j=1}^{N} \text{round}(100 \cdot W_{i,j}) \cdot x_{i,j} - \lambda \cdot L_{\max}$$
  với $\lambda = 50$ là hệ số phạt mất cân bằng tải.
- **5 Ràng buộc cứng bất khả xâm phạm:**
  1. **Ràng buộc Kỹ năng & Vai trò (RBAC Domain Constraint):** Nếu `EnforceRequiredSkill = true` và thành viên $j$ thiếu kỹ năng bắt buộc của việc $i$ hoặc chỉ mang vai trò `Viewer` $\Rightarrow x_{i,j} = 0$.
  2. **Không trùng lặp & Không bao giờ vô nghiệm:** $\sum_{j=1}^{N} x_{i,j} \le 1,\;\forall i$. Nếu tổng giờ thiếu hoặc không ai đủ kỹ năng, $\sum_j x_{i,j} = 0$ — công việc được đẩy an toàn vào `UnassignedBacklog`.
  3. **Giới hạn quỹ giờ khả dụng:** $\sum_{i=1}^{M} h_{i,j} x_{i,j} \le H_j^{\text{avail}},\;\forall j$.
  4. **Chống phân mảnh công việc (WIP Cap):** $\sum_{i=1}^{M} x_{i,j} \le \max\!\left(0,\; K_{\max} - \text{ActiveTasks}_j\right),\;\forall j$ (xử lý an toàn khi thành viên đã quá số việc từ trước để mô hình không bị `INFEASIBLE`).
  5. **Tuyến tính hóa Min-Max cân bằng tải:** $100 \cdot \left(H_j^{\text{active}} + \sum_{i=1}^{M} h_{i,j} x_{i,j}\right) \le L_{\max} \cdot \max\!\left(H_j^{\text{cap}}, H_j^{\text{active}}\right),\;\forall j$.

---

## 3. Bộ Kiểm chứng Giải tay Chuẩn 5×3 (Đối chứng Hội đồng)

Hệ thống cài sẵn bộ **Golden Hand-Calc Preset (5×3)** trên Backend (`CpSatSprintAllocationSolver.GetGoldenHandCalcBenchmark`) phục vụ kiểm thử tự động xUnit và đối chứng giải tay 100% từng con số (trong sản phẩm thực tế, toàn bộ thuật toán CP-SAT được gọi **tự động** ngay bên trong đường ống Trợ Lý AI, không hiển thị nút bấm thủ công trên thanh công cụ Backlog):

- **Tham số:** $\alpha = 0.45$, $\beta = 0.35$, $\gamma = 0.20$, $\lambda = 50$, $K_{\max} = 4$.
- **Nhân sự (3 người, cùng vận tốc $v_j = 2.0$ giờ/SP):**
  - **D1 (An):** Backend, Database — Capacity $20$h, đang gánh $4$h $\Rightarrow H_1^{\text{avail}} = 16$h.
  - **D2 (Bình):** Backend, Frontend — Capacity $20$h, đang gánh $0$h $\Rightarrow H_2^{\text{avail}} = 20$h.
  - **D3 (Chi):** Frontend, QA — Capacity $16$h, đang gánh $4$h $\Rightarrow H_3^{\text{avail}} = 12$h.
- **Công việc (5 việc):** `T1` (Backend, 5 SP = 10h, $P=0.90$), `T2` (Backend, 5 SP = 10h, $P=0.80$), `T3` (Frontend, 3 SP = 6h, $P=0.70$), `T4` (QA, 3 SP = 6h, $P=0.60$), `T5` (Backend, 5 SP = 10h, $P=0.40$).

### Ma trận $W_{i,j}$ tính bằng tay & Quy đổi `ScaledWeight = round(100 * W)`:

| Công việc \ Nhân sự | D1 (An - Avail 16h) | D2 (Bình - Avail 20h) | D3 (Chi - Avail 12h) |
| :--- | :---: | :---: | :---: |
| **T1 (Backend, 10h, P=0.90)** | **92.00** (9200) | 71.00 (7100) | 0 (Chặn kỹ năng) |
| **T2 (Backend, 10h, P=0.80)** | 78.00 (7800) | **68.25** (6825) | 0 (Chặn kỹ năng) |
| **T3 (Frontend, 6h, P=0.70)** | 0 (Chặn kỹ năng) | 77.00 (7700) | **62.00** (6200) |
| **T4 (QA, 6h, P=0.60)** | 0 (Chặn kỹ năng) | 0 (Chặn kỹ năng) | **72.50** (7250) |
| **T5 (Backend, 10h, P=0.40)** | 52.00 (5200) | **48.50** (4850) | 0 (Chặn kỹ năng) |

### Kết quả Đối chứng Tham lam vs CP-SAT:
- **Greedy Có Ràng buộc (duyệt từ $P_i$ cao đến thấp):**
  1. `T1` $\rightarrow$ `D1` (92.00, D1 còn 6h)
  2. `T2` $\rightarrow$ `D2` (68.25, D2 còn 10h)
  3. `T3` $\rightarrow$ `D2` (77.00 > 62.00, D2 chỉ còn 4h!)
  4. `T4` $\rightarrow$ `D3` (72.50, D3 còn 6h)
  5. `T5` (cần 10h Backend) $\rightarrow$ **BỊ ĐẨY KHỎI SPRINT** vì D1 chỉ còn 6h, D2 lỡ nhận T3 nên chỉ còn 4h, D3 không có kỹ năng Backend! Tổng = **4/5 việc**, $\sum W = 309.75$.
- **OR-Tools CP-SAT Toàn cục:**
  - CP-SAT nhìn toàn cục: chuyển `T3` từ D2 sang `D3` (mất $15.00$ điểm trên T3 nhưng giải phóng được đúng $10$h ở D2 để cứu `T5 = +48.50` điểm, lợi ròng $+33.50$ điểm!).
  - Kết quả tối ưu duy nhất: `T1->D1 (92.00)`, `T2->D2 (68.25)`, `T3->D3 (62.00)`, `T4->D3 (72.50)`, `T5->D2 (48.50)`.
  - Tải giờ sau phân công: D1 = $14/20$h ($70\%$), D2 = $20/20$h ($100\%$), D3 = $16/16$h ($100\%$) $\Rightarrow L_{\max}^* = 100$.
  - $\sum W = 343.25 \Rightarrow Z^* = 34325 - 50 \times 100 = \mathbf{29325}$, **xếp trọn 5/5 việc, 0% vi phạm**!

---

## 4. Kiến trúc Chống Ảo giác, Staging Redis & Nhật ký Phản chứng

1. **Chống ảo giác Rubric LLM (`VerifyAndNormalizeRubric`):** Nếu người dùng bật chấm ngữ cảnh bằng Gemini cho các công việc thật, bộ kiểm chứng bắt buộc LLM phải trích dẫn đúng `MatchedTaskId` nằm trong tập 10 task lịch sử gần nhất của thành viên. Nếu `MatchedTaskId` không khớp (AI bịa ID), điểm ngữ cảnh bị ép về `0` ngay lập tức.
2. **Bảo vệ Vai trò `Viewer` & Cảnh báo Minh bạch Trên Trợ Lý AI:** Khi đường ống Trợ Lý AI chạy `ApplyCpSatTeamAllocation`, nếu dự án chỉ có thành viên `Viewer` (chưa có kỹ sư/quản lý đủ quyền nhận việc), hệ thống giữ công việc ở trạng thái chưa phân công (`AssigneeUserId = null`) thay vì gán nhầm sang `Viewer`; nếu phải nới lỏng giới hạn kỹ năng/quỹ giờ mềm hoặc rớt sang dự phòng, hệ thống ghi rõ cảnh báo vào `proposal.Warnings` và hiển thị biểu ngữ cảnh báo ngay trên giao diện đề xuất (`ai-proposal-warning`).
3. **Định đoạt tất định (Deterministic Solver):** Với quy mô nhóm/sprint phổ thông (`<= 80` việc), `CpSatSprintAllocationSolver` khóa `num_search_workers:1` để mọi lần chạy và chấm kiểm thử đều lặp lại giống hệt nhau 100%.
4. **Nháp trên Redis & Ghi nhận MySQL Telemetry (RBAC):**
   - `POST /api/projects/{projectId}/allocation/solve` nháp toàn bộ phương án với khóa `alloc_{Guid}` (TTL 2 giờ) thông qua `IStateStagingService`, trả kèm `RunnerUps` giải thích cụ thể vì sao mỗi ứng viên dự bị bị loại (thiếu kỹ năng, vượt quỹ giờ, vượt giới hạn việc, hay bị CP-SAT đánh đổi toàn cục).
   - `POST /api/projects/{projectId}/allocation/apply` bắt buộc quyền `issue.assign` và `issue.update`, khóa mẫu demo (không cho áp dụng bản nháp giải tay 5×3 vào DB thật), chống áp dụng trùng (`409 Conflict` nếu Plan đã `applied`/`cancelled`), rồi cập nhật `Issue.AssigneeId`, `Issue.IsAiAssigned = true`, đồng thời lưu trọn bộ dấu vết vào `AiAssignmentRun` (`Strategy = "Hybrid"`, `TriggerSource = "SprintPlanning"`), `AiAssignmentCandidate`, `AiAssignmentDecision` (`Accepted` hoặc `Overridden` kèm `OverrideReason`), `IssueAssignmentHistory` và `ActivityLog`.
5. **Giải trình Lý do Đề xuất & Lựa chọn trên Ngăn kéo Modal Trợ Lý AI & Điểm Ưu tiên Việc con:**
   - Trong đường ống Trợ Lý AI, từng việc con (`ProposedSubTaskDto`) nhận điểm ưu tiên riêng từ BWM-TOPSIS (`0.75 × P_con + 0.25 × P_cha`) thay vì dùng chung một điểm cha cho mọi việc con, giúp CP-SAT ưu tiên giao các việc con lõi/rủi ro cao cho nhân sự phù hợp nhất trước.
   - Ngăn kéo chi tiết công việc cha và ngăn kéo `Việc con phụ trợ` trong Modal Trợ Lý AI đều hiển thị khối **Lý do đề xuất AI & Lý do lựa chọn** (nêu rõ căn cứ tách việc, ước lượng SP, thứ hạng BWM-TOPSIS, và điểm kỹ năng, tải giờ trước/sau, tải đỉnh $L_{\max}$ cùng đối chứng `RunnerUps` từ CP-SAT); dữ liệu lưu trữ khi áp dụng xuống Sprint hay Backlog vẫn giữ nguyên như cũ.

---

## 5. Tham chiếu Mã nguồn & Kiểm thử

| Thành phần | Vai trò | Đường dẫn |
| :--- | :--- | :--- |
| **Domain Contracts** | Tham số điều phối, cấu trúc Task/Member, Ma trận ô & Phản chứng Counterfactual | [`AllocationContracts.cs`](../../ProjectMgmt.Modules.Planning/Domain/Allocation/AllocationContracts.cs) |
| **Grounded Scorer** | Tính Skill Cosine có từ đồng nghĩa, chặn `Viewer` & kiểm chứng `MatchedTaskId` chống ảo giác | [`GroundedSuitabilityScorer.cs`](../../ProjectMgmt.Modules.Planning/Application/Allocation/GroundedSuitabilityScorer.cs) |
| **CP-SAT Solver** | Bộ giải `Google.OrTools.Sat`, 5 ràng buộc cứng, Min-Max $L_{\max}$, Baseline & bộ 5×3 | [`CpSatSprintAllocationSolver.cs`](../../ProjectMgmt.Modules.Planning/Application/Allocation/CpSatSprintAllocationSolver.cs) |
| **Allocation Service** | Nạp dữ liệu DB + điểm TOPSIS, tùy chọn Gemini Rubric, Redis Staging & commit MySQL | [`SprintAllocationService.cs`](../../ProjectMgmt.Solution/Services/Ai/SprintAllocationService.cs) |
| **Allocation API** | REST Endpoints `tasks`, `members`, `solve`, `apply` với kiểm tra RBAC & chống áp dụng lặp | [`SprintAllocationController.cs`](../../ProjectMgmt.Solution/Controllers/SprintAllocationController.cs) |
| **Allocation DTOs** | Hợp đồng JSON vào/ra API điều phối & nhật ký phản chứng | [`AllocationDtos.cs`](../../ProjectMgmt.Solution/Dtos/Ai/AllocationDtos.cs) |
| **Unit Tests** | Bộ kiểm thử xUnit đối chứng 5×3, Min-Max, Oversubscribed, Viewer/Skill, Chống bịa ID, Redis, RBAC & tích hợp trong Trợ Lý AI | [`CpSatSprintAllocationTests.cs`](../../ProjectMgmt.Tests/Services/CpSatSprintAllocationTests.cs) |
| **AI Pipeline Integration** | Gọi tự động `ApplyCpSatTeamAllocation` sau `ApplyBwmTopsisPrioritizationAsync` cho từng Story/Subtask BE-FE-QA | [`AiSprintDecompositionService.cs`](../../ProjectMgmt.Solution/Services/Ai/AiSprintDecompositionService.cs) |
| **Frontend Service & Spec** | Client Angular & kiểm thử Vitest cho `/allocation/*` (nút kích hoạt thủ công trên thanh công cụ Backlog đã gỡ bỏ) | [`allocation.service.ts`](../../frontend/projectmgmt-web/src/app/core/services/allocation.service.ts) |
