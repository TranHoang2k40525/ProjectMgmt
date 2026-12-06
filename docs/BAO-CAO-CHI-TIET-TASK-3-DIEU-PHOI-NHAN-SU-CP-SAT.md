# BÁO CÁO CHI TIẾT NHIỆM VỤ 3: BÀI TOÁN ĐIỀU PHỐI NHÂN SỰ TỐI ƯU SPRINT (GOOGLE OR-TOOLS CP-SAT)

> **Hệ thống:** ProjectMgmt Enterprise Scrum Platform  
> **Phạm vi phụ trách:** Nhiệm vụ 3 — Điều phối nhân sự tối ưu (Vận trù học / Operations Research)  
> **Tác giả / Nhóm thực hiện:** Nhánh `hoangtv`  
> **Nguyên tắc phân tách phạm vi nhóm:**  
> - **Tích hợp đầu vào Task 1 (BWM + TOPSIS):** Tái sử dụng trực tiếp điểm ưu tiên định lượng $P_i \in [0, 1]$ từ bảng `IssuePriorityCriteria` của dự án.  
> - **Giữ nguyên hoàn toàn Task 2 (Ước lượng Story Points — LightGBM + Embedding):** Không can thiệp vào phần việc của thành viên khác; động cơ điều phối đọc trực tiếp `Issue.StoryPoints` hiện hữu (mặc định 3 SP nếu chưa ước lượng, hoặc dữ liệu nhập tay ở bộ Giải tay).

---

## 1. Tóm tắt Nghiệp vụ & Giải pháp Kỹ thuật

Trong lập kế hoạch Sprint/Backlog, việc phân công công việc thủ công hoặc theo thuật toán **Tham lam (Greedy)** luôn gặp hai vấn đề nghiêm trọng:
1. **Tham lam không kiểm soát tải (Naive Top-Score):** Đẩy hết các task điểm cao cho 1–2 Senior giỏi nhất, làm quá tải $>100\%$ giờ công và dễ giao nhầm task trái chuyên môn.
2. **Tham lam có ràng buộc (Constrained Greedy):** Xếp tuần tự từng việc từ trên xuống dễ bị **kẹt cục bộ (Local Optimum)** — ví dụ kỹ sư Full-stack nhận nhầm một việc Frontend từ sớm, làm hết giờ để xử lý việc Backend bắt buộc phía sau khiến việc đó bị đẩy khỏi Sprint dù tổng năng lực cả đội vẫn đủ.

Nhiệm vụ 3 triển khai bộ giải tối ưu hóa tổ hợp công nghiệp **Google OR-Tools CP-SAT (`Google.OrTools` v9.15.6755)** — kết hợp Lập trình ràng buộc (*Constraint Programming*) và Bộ giải thỏa mãn logic (*SAT Solver*) — để tìm nghiệm tối ưu toàn cục trên biến nhị phân $x_{i,j} \in \{0, 1\}$, đi kèm **Nhật ký Phản chứng (Counterfactual Audit Log)** giải thích tường minh vì sao CP-SAT chọn nhân sự A và loại các ứng viên B, C.

---

## 2. Công thức Toán học Chính xác (Phục vụ Giải tay & Bảo vệ)

Với tập gồm $M$ công việc $i \in \{1, \dots, M\}$ và $N$ thành viên khả dụng $j \in \{1, \dots, N\}$:

### 2.1. Thông số đầu vào & Điểm phù hợp $W_{i,j}$
1. **Thời gian ước lượng thực hiện của công việc $i$ nếu giao cho người $j$:**
   $$h_{i,j} = \max\!\left(1,\; \lceil \max(0.5, SP_i) \times \max(0.5, v_j) \rceil\right)$$
   trong đó $SP_i$ là `StoryPoints` của công việc $i$ và $v_j$ là vận tốc giờ/SP lịch sử của thành viên $j$ (mặc định $2.0$ giờ/SP cho nhân sự mới / Cold-start).
2. **Quỹ giờ trống thực tế trong Sprint:**
   $$H_j^{\text{avail}} = \max\!\left(0,\; H_j^{\text{cap}} - H_j^{\text{active}}\right)$$
   với $H_j^{\text{cap}}$ lấy từ bảng năng lực `SprintMemberCapacity` (mặc định $40$h) và $H_j^{\text{active}}$ là tổng giờ các công việc chưa `Done` người $j$ đang gánh.
3. **Điểm phù hợp đa thành phần trên thang $0..100$:**
   $$W_{i,j} = \alpha \cdot (100 \cdot P_i) + \beta \cdot S_{i,j} + \gamma \cdot C_{i,j}$$
   Tham số mặc định: $\alpha = 0.45$ (ưu tiên BWM-TOPSIS $P_i \in [0, 1]$), $\beta = 0.35$ (khớp kỹ năng TF-IDF Cosine có mở rộng từ đồng nghĩa kỹ thuật $S_{i,j} \in [0, 100]$), $\gamma = 0.20$ (liên kết ngữ cảnh lịch sử 4 mức $C_{i,j} \in \{0, 30, 70, 100\}$), với $\alpha + \beta + \gamma = 1.00$.

### 2.2. Hàm mục tiêu Số nguyên & 5 Ràng buộc Cứng
- **Biến quyết định:** $x_{i,j} \in \{0, 1\}$ ($1$ nếu giao việc $i$ cho người $j$) và biến nguyên phụ tải đỉnh $L_{\max} \in [0, 100] \cap \mathbb{Z}$.
- **Hàm mục tiêu tối đa hóa (nhân hệ số 100 thành Int64 theo chuẩn CP-SAT):**
  $$\max Z = \sum_{i=1}^{M}\sum_{j=1}^{N} \text{round}(100 \cdot W_{i,j}) \cdot x_{i,j} - \lambda \cdot L_{\max} \qquad (\lambda = 50)$$
- **5 Ràng buộc cứng bất khả xâm phạm:**
  1. **Kỹ năng & Vai trò (Hard Skill + Viewer Block):** Nếu bật `EnforceRequiredSkill` và thành viên $j$ thiếu kỹ năng bắt buộc của việc $i$ hoặc chỉ có vai trò `Viewer` $\Rightarrow x_{i,j} = 0$.
  2. **Tối đa 1 người / 1 việc & Luôn khả thi:** $\sum_{j=1}^{N} x_{i,j} \le 1,\;\forall i$. Việc không đủ giờ hoặc thiếu người hợp lệ sẽ mang tổng $= 0$ và được đưa sang `UnassignedBacklog`.
  3. **Giới hạn quỹ giờ khả dụng:** $\sum_{i=1}^{M} h_{i,j} x_{i,j} \le H_j^{\text{avail}},\;\forall j$.
  4. **Giới hạn số việc (WIP Cap):** $\sum_{i=1}^{M} x_{i,j} \le \max\!\left(0,\; K_{\max} - \text{ActiveTasks}_j\right),\;\forall j$ (đảm bảo không vô nghiệm ngay cả khi thành viên đã gánh $\ge K_{\max}$ việc từ trước).
  5. **Tuyến tính hóa Cân bằng tải Min-Max:**
     $$100 \cdot \left(H_j^{\text{active}} + \sum_{i=1}^{M} h_{i,j} x_{i,j}\right) \le L_{\max} \cdot \max\!\left(H_j^{\text{cap}}, H_j^{\text{active}}\right),\;\forall j$$

---

## 3. Hướng dẫn Giải tay Chuẩn 5×3 & Đối chứng Kết quả Phần mềm

Trên giao diện **Backlog $\rightarrow$ Điều phối CP-SAT**, bấm nút **"Nạp mẫu Giải tay (5×3)"** để chạy đúng bộ số liệu bảng trắng dưới đây (hệ thống khóa `num_search_workers = 1` cho $\le 80$ công việc nên kết quả lặp lại giống hệt 100%):

### 3.1. Đầu vào chuẩn 5 Công việc × 3 Nhân sự
- **Tham số:** $\alpha = 0.45$, $\beta = 0.35$, $\gamma = 0.20$, $\lambda = 50$, $K_{\max} = 4$, vận tốc $v_j = 2.0$ giờ/SP cho cả 3 người.
- **Nhân sự:**
  - `D1 — An (Backend Senior)`: Kỹ năng `{Backend, Database}`, Capacity $= 20$h, đang làm `4h` (1 việc) $\Rightarrow H_1^{\text{avail}} = \mathbf{16h}$.
  - `D2 — Bình (Fullstack)`: Kỹ năng `{Backend, Frontend}`, Capacity $= 20$h, đang làm `0h` $\Rightarrow H_2^{\text{avail}} = \mathbf{20h}$.
  - `D3 — Chi (Frontend & QA)`: Kỹ năng `{Frontend, QA}`, Capacity $= 16$h, đang làm `4h` (1 việc) $\Rightarrow H_3^{\text{avail}} = \mathbf{12h}$.
- **Công việc:** `T1` (`Backend`, 5 SP = 10h, $P=0.90$), `T2` (`Backend`, 5 SP = 10h, $P=0.80$), `T3` (`Frontend`, 3 SP = 6h, $P=0.70$), `T4` (`QA`, 3 SP = 6h, $P=0.60$), `T5` (`Backend`, 5 SP = 10h, $P=0.40$).

### 3.2. Tính tay Ma trận $W_{i,j} = 45 P_i + 0.35 S_{i,j} + 0.20 C_{i,j}$

| Task | `D1 — An` (Avail 16h) | `D2 — Bình` (Avail 20h) | `D3 — Chi` (Avail 12h) |
| :--- | :--- | :--- | :--- |
| **T1 (Backend, 10h, P=0.90)** | $40.50 + 31.50 + 20.00 = \mathbf{92.00}$ *(Chọn)* | $40.50 + 24.50 + 6.00 = 71.00$ | `0` *(Chặn kỹ năng)* |
| **T2 (Backend, 10h, P=0.80)** | $36.00 + 28.00 + 14.00 = 78.00$ | $36.00 + 26.25 + 6.00 = \mathbf{68.25}$ *(Chọn)* | `0` *(Chặn kỹ năng)* |
| **T3 (Frontend, 6h, P=0.70)** | `0` *(Chặn kỹ năng)* | $31.50 + 31.50 + 14.00 = 77.00$ | $31.50 + 24.50 + 6.00 = \mathbf{62.00}$ *(Chọn)* |
| **T4 (QA, 6h, P=0.60)** | `0` *(Chặn kỹ năng)* | `0` *(Chặn kỹ năng)* | $27.00 + 31.50 + 14.00 = \mathbf{72.50}$ *(Chọn)* |
| **T5 (Backend, 10h, P=0.40)** | $18.00 + 28.00 + 6.00 = 52.00$ | $18.00 + 24.50 + 6.00 = \mathbf{48.50}$ *(Chọn)* | `0` *(Chặn kỹ năng)* |

### 3.3. Chứng minh trên bảng trắng: Vì sao CP-SAT thắng Greedy?
- **Bước 1 (Greedy Có Ràng buộc duyệt theo $P_i$ giảm dần):**
  - `T1 (10h)` $\rightarrow$ `D1` (92.00; D1 còn 6h)
  - `T2 (10h)` $\rightarrow$ `D2` (68.25; D2 còn 10h) *(vì D1 chỉ còn 6h < 10h)*
  - `T3 (6h)` $\rightarrow$ `D2` (77.00 > 62.00; D2 còn 4h)
  - `T4 (6h)` $\rightarrow$ `D3` (72.50; D3 còn 6h)
  - `T5 (10h Backend)` $\rightarrow$ **RỚT KHỎI SPRINT** vì D1 chỉ còn 6h, D2 chỉ còn 4h, D3 không biết Backend!  
  $\Rightarrow$ **Greedy chỉ giao được 4/5 việc**, $\sum W = 92.00 + 68.25 + 77.00 + 72.50 = \mathbf{309.75}$.
- **Bước 2 (CP-SAT Tối ưu Toàn cục):**
  - CP-SAT phát hiện nếu hy sinh `15.00` điểm bằng cách chuyển `T3 (6h Frontend)` từ `D2` sang `D3` (đang còn 6h sau `T4`), thì `D2` giữ nguyên được `10h` trống để gánh trọn `T5 (+48.50đ)` $\Rightarrow$ **Lợi ròng toàn cục $+33.50$ điểm**!
  - Lời giải tối ưu: `T1->D1 (92.00)`, `T2->D2 (68.25)`, `T3->D3 (62.00)`, `T4->D3 (72.50)`, `T5->D2 (48.50)`.
  - Tải giờ sau phân công: D1 = $14/20$h ($70\%$), D2 = $20/20$h ($100\%$), D3 = $16/16$h ($100\%$) $\Rightarrow L_{\max}^* = \mathbf{100}$.
  - Kiểm tra hàm mục tiêu: $\sum W = \mathbf{343.25} \Rightarrow Z^* = 34325 - 50 \times 100 = \mathbf{29325}$, **giao trọn 5/5 việc, 0% vi phạm**!
  - Counterfactual trên dòng `T3`: D2 (`77.00đ`) bị đánh dấu `"Đánh đổi tối ưu toàn cục (Tối đa hóa tổng điểm W & cân bằng tải đỉnh L_max = 100%)"` — người đọc hiểu ngay nguyên nhân thay vì thấy AI gợi ý kỳ lạ.

---

## 4. Kiến trúc Chống Ảo giác, Lưu Nháp Redis & Luồng Nghiệp vụ End-to-End

1. **Chống ảo giác LLM (`VerifyAndNormalizeRubric`):** Nếu điều phối viên bật tùy chọn `Dùng Gemini Rubric ngữ cảnh` cho dữ liệu thật, Prompt bắt buộc LLM trả kèm `MatchedTaskId` trong danh sách 10 task lịch sử gần nhất của thành viên đó; nếu ID không tồn tại trong lịch sử thật, điểm ngữ cảnh tự động bị ép về `0`.
2. **Phân lớp Đệm Nháp Redis (Human-in-the-Loop):** `POST /api/projects/{projectId}/allocation/solve` lưu kế hoạch nháp vào Redis với khóa `alloc_{Guid}` (TTL 2 giờ). Người quản lý xem tải trước/sau, xem lý do phản chứng hoặc chọn lại nhân sự thay thế + nhập lý do.
3. **Ghi CSDL An toàn & Bảo mật RBAC:**
   - `POST /api/projects/{projectId}/allocation/apply` kiểm tra bắt buộc cả `issue.assign` và `issue.update` (`403 Forbidden` nếu thiếu).
   - Chặn tuyệt đối việc bấm áp dụng đối với bộ mẫu Giải tay (`isDemoPreset`) và chặn áp dụng lặp (`409 Conflict` nếu Plan đã `applied`).
   - Ghi nguyên tử vào `Issues.AssigneeId`, `Issues.IsAiAssigned`, `AiAssignmentRun` (`Strategy = "Hybrid"`, `TriggerSource = "SprintPlanning"`), `AiAssignmentCandidate`, `AiAssignmentDecision` (`Accepted` / `Overridden` + `OverrideReason`), `IssueAssignmentHistory` và `ActivityLog`.

---

## 5. Danh mục Tệp Mã nguồn Đã Triển khai

### Backend (.NET 10 / C# 13)
- [`Directory.Packages.props`](../Directory.Packages.props) — Khai báo phiên bản chuẩn `Google.OrTools` `9.15.6755`.
- [`Planning.Application.csproj`](../ProjectMgmt.Modules.Planning/Application/Planning.Application.csproj) & [`ProjectMgmt.Solution.csproj`](../ProjectMgmt.Solution/ProjectMgmt.Solution.csproj) — Tham chiếu `Google.OrTools`.
- [`AllocationContracts.cs`](../ProjectMgmt.Modules.Planning/Domain/Allocation/AllocationContracts.cs) — Hợp đồng đầu vào/ra bất biến cho CP-SAT, ma trận ô & Counterfactual Audit.
- [`GroundedSuitabilityScorer.cs`](../ProjectMgmt.Modules.Planning/Application/Allocation/GroundedSuitabilityScorer.cs) — Chấm Skill Cosine có đồng nghĩa kỹ thuật, chặn `Viewer` & kiểm chứng `MatchedTaskId`.
- [`CpSatSprintAllocationSolver.cs`](../ProjectMgmt.Modules.Planning/Application/Allocation/CpSatSprintAllocationSolver.cs) — Bộ giải `Google.OrTools.Sat`, 5 ràng buộc cứng, tuyến tính hóa Min-Max $L_{\max}$, Baseline đối chứng & bộ chuẩn 5×3.
- [`AllocationDtos.cs`](../ProjectMgmt.Solution/Dtos/Ai/AllocationDtos.cs) — Hợp đồng DTO cho 4 endpoint REST.
- [`SprintAllocationService.cs`](../ProjectMgmt.Solution/Services/Ai/SprintAllocationService.cs) — Nạp dữ liệu thật từ DB + điểm TOPSIS, tùy chọn Gemini Rubric, Staging Redis & commit MySQL Telemetry.
- [`SprintAllocationController.cs`](../ProjectMgmt.Solution/Controllers/SprintAllocationController.cs) — Endpoints `GET tasks`, `GET members`, `POST solve`, `POST apply` kèm RBAC guard.
- [`Program.cs`](../ProjectMgmt.Solution/Program.cs) — Đăng ký DI (`IGroundedSuitabilityScorer`, `ICpSatSprintAllocationSolver`, `ISprintAllocationService`).

### Kiểm thử Backend & Frontend (Angular 21)
- [`CpSatSprintAllocationTests.cs`](../ProjectMgmt.Tests/Services/CpSatSprintAllocationTests.cs) — 9 test cases (Benchmark 5×3, Min-Max Load Equalization, Oversubscribed Backlog, Skill & Viewer Block, Already-Overloaded Safe Handling, Anti-Hallucination `MatchedTaskId`, Redis-before-Commit + `409 Conflict` + Demo Readonly, RBAC `403`).
- [`allocation.service.ts`](../frontend/projectmgmt-web/src/app/core/services/allocation.service.ts) & [`allocation.service.spec.ts`](../frontend/projectmgmt-web/src/app/core/services/allocation.service.spec.ts) — Client Angular + HTTP test spec.
- [`sprint-allocation-modal.ts`](../frontend/projectmgmt-web/src/app/features/backlog/components/sprint-allocation-modal/sprint-allocation-modal.ts) (`.html`, `.scss`, `.spec.ts`) — Modal 2 tab sử dụng 100% Google Material Symbols Outlined (Bảng điều phối CP-SAT, tải Trước $\rightarrow$ Sau, chỉnh tay nhân sự + Counterfactual, bảng đối chứng Baseline & tab Trọng số + Ma trận Giải tay 5×3).
- [`backlog-page.ts`](../frontend/projectmgmt-web/src/app/features/backlog/backlog-page.ts) & [`backlog-page.html`](../frontend/projectmgmt-web/src/app/features/backlog/backlog-page.html) — Gắn nút **`Điều phối CP-SAT`** trên thanh công cụ Backlog.

### Tài liệu AI đã đồng bộ
- [`docs/ai/08-dieu-phoi-nhan-su-cpsat.md`](./ai/08-dieu-phoi-nhan-su-cpsat.md)
- [`docs/ai/CAM-NANG-TOAN-DIEN-MODULE-AI.md`](./ai/CAM-NANG-TOAN-DIEN-MODULE-AI.md)
- [`docs/CAM-NANG-HOC-THUOC-BAO-VE-DO-AN-PROJECTMGMT.docx`](./CAM-NANG-HOC-THUOC-BAO-VE-DO-AN-PROJECTMGMT.docx)

---

## 6. Bằng chứng Kiểm thử Thực tế Đã Chạy Sau Chỉnh sửa Cuối

| Hạng mục Kiểm thử | Lệnh Thực thi | Kết quả Quan sát Thực tế |
| :--- | :--- | :--- |
| **Unit & Integration Tests Task 3** | `dotnet test ProjectMgmt.Tests\ProjectMgmt.Tests.csproj --filter "FullyQualifiedName~CpSatSprintAllocationTests"` | **9/9 Passed**, 0 Failed (tính cả 5×3 Hand-Calc $Z^*=29325, L_{\max}^*=100$, Anti-Hallucination & RBAC `403`). |
| **Toàn bộ Test Suite Backend** | `dotnet test ProjectMgmt.Tests\ProjectMgmt.Tests.csproj --no-build` | **2.528 Passed, 0 Failed**, 24 `*MySqlTests` Skipped (do chạy không kết nối test MySQL chuyên dụng). |
| **Frontend Allocation Specs & Build** | `ng test --watch=false --include ...allocation...` & `ng build` | **2/2 Passed** (`allocation.service.spec.ts`, `sprint-allocation-modal.spec.ts`), **`ng build` thành công 0 lỗi TypeScript**. |

