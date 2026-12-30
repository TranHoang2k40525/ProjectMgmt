# BÁO CÁO CHI TIẾT TRIỂN KHAI TASK 1: BÀI TOÁN XẾP HẠNG ƯU TIÊN CÔNG VIỆC (BWM + TOPSIS)

> **Dự án**: ProjectMgmt Enterprise Scrum Platform  
> **Tên chính thức của Task 1**: **Bài toán Xếp hạng Ưu tiên Công việc (Task Prioritization) bằng Mô hình Ra quyết định Đa tiêu chí (MCDM) kết hợp BWM + TOPSIS**  
> **Nhánh tích hợp mục tiêu**: `hoaizz` (dựa trên commit gốc `origin/hoaizz`)  
> **Trạng thái**: Hoàn thiện đầy đủ Backend, AI Pipeline, Database MySQL, Frontend UI, Unit Tests, E2E trình duyệt và Tài liệu kỹ thuật.

---

## 1. TÊN GỌI VÀ BẢN CHẤT CỦA TASK 1: TASK 1 LÀ LÀM GÌ?

### 1.1. Tên và Định nghĩa Bài toán
**Task 1 là Bài toán Xếp hạng Ưu tiên (Task Prioritization)** thuộc nhánh **Ra quyết định Đa tiêu chí (MCDM — Multi-Criteria Decision Making)**, sử dụng bộ đôi thuật toán chuẩn hóa quốc tế:
1. **BWM (Best-Worst Method — Jafar Rezaei, 2015)**: Thuật toán lấy ý kiến chuyên gia (Product Owner / Scrum Master) theo cặp so sánh ít câu hỏi nhất ($2n - 3 = 5$ cặp cho 4 tiêu chí), giải quy hoạch tuyến tính (Linear Programming) để tìm bộ trọng số tối ưu $\mathbf{w}^* = (w_1, w_2, w_3, w_4)$ và kiểm định tính nhất quán logic thông qua tỉ số $CR^I \le 0.10$.
2. **TOPSIS (Technique for Order of Preference by Similarity to Ideal Solution — Hwang & Yoon, 1981)**: Thuật toán xếp hạng dựa trên khoảng cách hình học Euclid trong không gian nhiều chiều, tìm ra công việc **gần cực lý tưởng tốt $A^+$ nhất** và **xa cực lý tưởng xấu $A^-$ nhất**, cho ra điểm số chuẩn hóa $P_i \in [0, 1]$ và thứ hạng rõ ràng (`#1..#m`).

### 1.2. Task 1 giải quyết vấn đề gì trong dự án ProjectMgmt?
Trước khi có Task 1, việc chọn mức ưu tiên công việc (`Highest`, `High`, `Medium`, `Low`) trong Product Backlog, Sprint Planning và đề xuất từ Trợ Lý AI chỉ dựa trên cảm tính hoặc một nhãn đơn lẻ. Khi các công việc có tiêu chí mâu thuẫn nhau — ví dụ *Task có giá trị kinh doanh rất lớn nhưng tốn nhiều công (Story Points cao), còn Task khác dễ làm nhưng ít giá trị* — Scrum Master khó sắp xếp thứ tự thi công khách quan, và phương pháp tỷ số tuyến tính kiểu **WSJF** rất dễ bị **đảo lộn thứ hạng (rank reversal)** chỉ vì ước lượng Story Point lệch nhẹ 1 bậc.

**Task 1 giải quyết trọn vẹn 4 nhiệm vụ cốt lõi:**
1. **Chuẩn hóa 4 tiêu chí đánh giá Scrum**: `BusinessValue` (Giá trị nghiệp vụ, chiều Lợi ích `+`), `TimeCriticality` (Tính cấp bách, chiều Lợi ích `+`), `RiskReduction` (Giảm thiểu rủi ro / cơ hội, chiều Lợi ích `+`), và `StoryPoints` (Công sức thực thi, chiều Chi phí `-`).
2. **Cung cấp động cơ toán học chính xác & kiểm chứng được bằng giải tay**: Giải Linear BWM bằng Two-Phase Simplex (quy tắc Bland, không phụ thuộc thư viện nhị phân ngoài), tính toàn bộ ma trận chuẩn hóa $R$, ma trận có trọng số $V$, hai cực lý tưởng $A^+, A^-$, khoảng cách Euclid $S_i^+, S_i^-$, điểm $P_i$ và kiểm định độ ổn định thứ hạng bằng hệ số tương quan hạng Kendall's $\tau$ so với WSJF.
3. **Tích hợp tự động vào Trợ Lý AI (AI Sprint Decomposition)**: Khi AI phân rã yêu cầu/tài liệu thành danh sách công việc Sprint, AI tự ước lượng các chỉ số Fibonacci thô (`rawBusinessValue`, `rawTimeCriticality`, `rawRiskReduction`), đường ống backend tự chạy BWM + TOPSIS để chấm điểm `TopsisPriorityScore`, `TopsisRank`, ánh xạ mức ưu tiên thật theo cấu hình dự án và sắp xếp bảng đề xuất theo thứ tự ưu tiên khoa học.
4. **Xây dựng giao diện quản trị trực quan & lưu trữ bền vững**: Cho phép cấu hình trọng số BWM theo từng dự án (lưu trong MySQL), xem thử/giải tay đối chứng 4 task mẫu ngay trên modal, chỉnh điểm Fibonacci từng task thật và nhấn **Áp dụng** (kiểm soát phân quyền RBAC) để ghi lại thứ tự kéo-thả Backlog (`Position`) và mức ưu tiên (`PriorityId`) vào Database.

---

## 2. KIẾN TRÚC TỔNG THỂ VÀ MÔ HÌNH TOÁN HỌC ĐÃ XÂY DỰNG

### 2.1. Sơ đồ Kiến trúc Luồng Dữ liệu (Architectural Purity)

```mermaid
flowchart TD
    PO["Product Owner / Scrum Master\n(Chọn Tiêu chí Quan trọng nhất & Ít quan trọng nhất)"] --> BWM_UI["Giao diện Cấu hình BWM\n(Thang Saaty 1..9 & Slider)"]
    BWM_UI --> LP_ENGINE["Bộ Giải Quy Hoạch Tuyến Tính BWM\n(Simplex Hai Pha & Chỉ Số Nhất Quán CR^I)"]
    LP_ENGINE --> DB_STORE["Kho Lưu Trữ Dự Án\n(Cấu Hình Trọng Số & Tiêu Chí Công Việc)"]

    SRC["Nguồn Công Việc\n(Backlog, Sprint hoặc Đề Xuất AI)"] --> MATRIX["Ma Trận Quyết Định 4 Tiêu Chí\n(3 Lợi Ích + 1 Chi Phí)"]
    DB_STORE --> MATRIX
    MATRIX --> NORM["Chuẩn Hóa Vector & Nhân Trọng Số BWM"]
    NORM --> IDEAL["Xác Định Cực Lý Tưởng Tốt & Lý Tưởng Xấu"]
    IDEAL --> RANK["Tính Khoảng Cách Euclid & Điểm TOPSIS P_i"]
    RANK --> CHECK["Kiểm Chứng Ổn Định Kendall tau vs WSJF"]
    CHECK --> APPLY["Bảng Xếp Hạng & Đồng Bộ Thứ Tự Dự Án (RBAC)"]

    AI_AGENT["Đường Ống Trợ Lý AI Phân Rã Sprint"] --> MATRIX
    AI_AGENT --> DB_STORE
```

### 2.2. Công thức Toán học Cài đặt Chính thức

#### Phần A — Giải Trọng số Linear BWM (Two-Phase Simplex + Bland's Rule)
Với tập tiêu chí $C = \{C_1, \dots, C_n\}$ ($n = 4$), tiêu chí tốt nhất $B$ và kém nhất $W$:
- Vector $A_B = (a_{B1}, \dots, a_{Bn})$ với $a_{BB} = 1$, và $A_W = (a_{1W}, \dots, a_{nW})^T$ với $a_{WW} = 1$ thuộc $[1, 9]$.
- Mô hình tối ưu tuyến tính trên $(w_1, \dots, w_n, \xi^L)$:
  $$\min \xi^L$$
  Ràng buộc:
  - $|w_B - a_{Bj} w_j| \le \xi^L \quad \forall j$
  - $|w_j - a_{jW} w_W| \le \xi^L \quad \forall j$
  - $\sum_{j=1}^n w_j = 1, \quad w_j \ge 0, \quad \xi^L \ge 0$
- Tỉ số nhất quán đầu vào (Input-Based CR — Rezaei, 2020):
  $$CR^I = \max_{j \neq B, W} \frac{|a_{Bj} \cdot a_{jW} - a_{BW}|}{a_{BW}^2 - a_{BW}} \quad (a_{BW} > 1)$$
  Ngưỡng chấp nhận nhất quán: $CR^I \le 0.10$.

#### Phần B — Thuật toán Xếp hạng 6 bước TOPSIS & Các Ca Biên
1. **Chuẩn hóa vector**: $r_{ij} = \frac{x_{ij}}{\sqrt{\sum_{k=1}^m x_{kj}^2}}$ (nếu chuẩn cột $= 0$ thì gán $r_{ij} = 0$).
2. **Ma trận có trọng số**: $v_{ij} = w_j \cdot r_{ij}$.
3. **Cực lý tưởng**:
   - Lợi ích ($C_1, C_2, C_3$): $v_j^+ = \max_i v_{ij}$, $v_j^- = \min_i v_{ij}$.
   - Chi phí ($C_4$ — Story Points): $v_j^+ = \min_i v_{ij}$, $v_j^- = \max_i v_{ij}$.
4. **Khoảng cách Euclid**: $S_i^+ = \sqrt{\sum_j (v_{ij} - v_j^+)^2}$, $S_i^- = \sqrt{\sum_j (v_{ij} - v_j^-)^2}$.
5. **Điểm tương đối TOPSIS**: $P_i = \frac{S_i^-}{S_i^+ + S_i^-} \in [0, 1]$ (nếu $m = 1$ gán $P_1 = 1.0$; nếu mọi task giống hệt nhau nên $S_i^+ + S_i^- = 0$ gán $P_i = 0.5$ để chống chia `0`/`NaN`).
6. **Ánh xạ mức ưu tiên chuẩn ProjectMgmt**:
   - $P_i \ge 0.70 \rightarrow$ `Highest` (hoặc mức cao nhất cấu hình trên dự án)
   - $0.50 \le P_i < 0.70 \rightarrow$ `High`
   - $0.30 \le P_i < 0.50 \rightarrow$ `Medium`
   - $P_i < 0.30 \rightarrow$ `Low`

---

## 3. DANH MỤC CHI TIẾT TẤT CẢ CÁC FILE ĐÃ LÀM (24 FILES / 24 COMMITS RIÊNG)

Mỗi tệp dưới đây tương ứng **1 commit độc lập** để phục vụ rà soát mã nguồn rõ ràng theo từng thành phần:

### 3.1. Nhóm Backend Lõi Toán Học & Domain (`Planning` Module)
1. [`ProjectMgmt.Modules.Planning/Domain/Prioritization/PrioritizationContracts.cs`](../ProjectMgmt.Modules.Planning/Domain/Prioritization/PrioritizationContracts.cs) *(Thêm mới)*: Định nghĩa `CriterionDirection`, `PrioritizationCriterionDefinition`, `DefaultScrumCriteria`, `BwmCriteriaWeightsRequest`, `BwmWeightsResult`, `TopsisTaskInput`, `TopsisCriterionBreakdown`, `TopsisRankedTaskResult`, `TopsisRankingResult`.
2. [`ProjectMgmt.Modules.Planning/Application/Prioritization/BwmWeightSolver.cs`](../ProjectMgmt.Modules.Planning/Application/Prioritization/BwmWeightSolver.cs) *(Thêm mới)*: Cài đặt `IBwmWeightSolver` / `BwmWeightSolver` giải LP bằng Two-Phase Simplex + quy tắc Bland, kiểm tra ràng buộc đầu vào ($1..9$, $B \neq W$) và tính $CR^I$.
3. [`ProjectMgmt.Modules.Planning/Application/Prioritization/TopsisTaskRanker.cs`](../ProjectMgmt.Modules.Planning/Application/Prioritization/TopsisTaskRanker.cs) *(Thêm mới)*: Cài đặt `ITopsisTaskRanker` / `TopsisTaskRanker` chạy 6 bước TOPSIS, tính WSJF baseline, Kendall's $\tau$ và xử lý an toàn ca biên (`m=0`, `m=1`, cột 0, hàng trùng nhau).

### 3.2. Nhóm Backend API, Database & Tích Hợp Trợ Lý AI (`ProjectMgmt.Solution`)
4. [`ProjectMgmt.Solution/Dtos/Ai/PrioritizationDtos.cs`](../ProjectMgmt.Solution/Dtos/Ai/PrioritizationDtos.cs) *(Thêm mới)*: Bộ DTO vào/ra REST API (`BwmConfigDto`, `BwmConfigResponseDto`, `RankTasksRequestDto`, `RankTasksResponseDto`, `TopsisRankedTaskItemDto`, `StabilityComparisonDto`, `ApplyPrioritizationRequestDto`, `ApplyPrioritizationResponseDto`).
5. [`ProjectMgmt.Solution/Dtos/Ai/AiSprintProposalDto.cs`](../ProjectMgmt.Solution/Dtos/Ai/AiSprintProposalDto.cs) *(Cập nhật)*: Bổ sung `AppliedBwmWeights`, `BwmConsistencyRatio` vào `AiSprintProposalDto` và `RawBusinessValue`, `RawTimeCriticality`, `RawRiskReduction`, `TopsisPriorityScore`, `TopsisRank` vào `ProposedTaskDto`.
6. [`ProjectMgmt.Solution/Services/Ai/ProjectPrioritizationService.cs`](../ProjectMgmt.Solution/Services/Ai/ProjectPrioritizationService.cs) *(Thêm mới)*: Tự động khởi tạo bảng `ProjectBwmConfig` và `IssuePriorityCriteria` (chuẩn `utf8mb4_0900_ai_ci`), lưu/đọc cấu hình BWM theo dự án, nạp danh sách việc chưa Done, thực thi xếp hạng kèm kiểm chứng độ ổn định khi nhiễu +1 bậc Fibonacci, và áp dụng xuống `Issue.PriorityId` + `Issue.Position` (bước nhảy `1000m`).
7. [`ProjectMgmt.Solution/Controllers/PrioritizationController.cs`](../ProjectMgmt.Solution/Controllers/PrioritizationController.cs) *(Thêm mới)*: Mở 6 endpoint `/api/projects/{projectId}/prioritization/*` (`GET config`, `POST bwm-preview`, `PUT config`, `GET tasks`, `POST rank`, `POST apply`) kèm phân quyền RBAC chặt chẽ (`backlog.rank`, `issue.update`, `project.settings.manage`, `sprint.create`).
8. [`ProjectMgmt.Solution/Program.cs`](../ProjectMgmt.Solution/Program.cs) *(Cập nhật)*: Đăng ký DI cho `IBwmWeightSolver` (Singleton), `ITopsisTaskRanker` (Singleton) và `IProjectPrioritizationService` (Scoped).
9. [`ProjectMgmt.Solution/Prompts/SprintDecompositionSystemPrompt.md`](../ProjectMgmt.Solution/Prompts/SprintDecompositionSystemPrompt.md) *(Cập nhật)*: Yêu cầu mô hình LLM trả thêm 3 trường số Fibonacci (`rawBusinessValue`, `rawTimeCriticality`, `rawRiskReduction`) trong schema JSON đề xuất.
10. [`ProjectMgmt.Solution/Services/Ai/AiSprintDecompositionService.cs`](../ProjectMgmt.Solution/Services/Ai/AiSprintDecompositionService.cs) *(Cập nhật)*: Phân tích 3 trường tiêu chí thô (hoặc nội suy hợp lý theo mức ưu tiên/Rollover/Bug nếu thiếu), gọi `ApplyBwmTopsisPrioritizationAsync` sau bước sinh và làm lại kế hoạch Sprint, bảo toàn Hotfix Rollover Bug và sắp xếp danh sách theo `TopsisRank`.

### 3.3. Nhóm Kiểm Thử Tự Động Backend (`ProjectMgmt.Tests`)
11. [`ProjectMgmt.Tests/Services/BwmTopsisPrioritizationTests.cs`](../ProjectMgmt.Tests/Services/BwmTopsisPrioritizationTests.cs) *(Thêm mới — 9 Unit/Integration Tests)*:
    - Đối chứng khớp tuyệt đối bài giải tay (`w = [0.4875, 0.2625, 0.1750, 0.0750]`, `xi* = 0.0375`, `CR^I = 0.0667`, 4 task `T2 > T1 > T3 > T4`).
    - Kiểm thử bộ input nhất quán tuyệt đối (`xi* = 0, CR^I = 0`), bài toán $n \neq 4$, $a_{BW}=1$.
    - Chứng minh độ ổn định Kendall's $\tau = 1.0$ của TOPSIS trước nhiễu Story Points so với WSJF bị đảo hạng ($\tau = 0.6667$).
    - Kiểm thử ca biên (`m=0`, `m=1`, cột bằng 0, mọi task giống nhau không sinh `NaN`) và đầu vào sai ($B = W$, ngoài thang $1..9$).
    - Kiểm thử pipeline tích hợp `AiSprintDecompositionService.ExecutePipelineAsync` parsing JSON và gán `TopsisPriorityScore`, `TopsisRank`, `AppliedBwmWeights`, `BwmConsistencyRatio`.

### 3.4. Nhóm Giao Diện & Kiểm Thử Frontend (`frontend/projectmgmt-web`)
12. [`frontend/projectmgmt-web/src/app/core/services/prioritization.service.ts`](../frontend/projectmgmt-web/src/app/core/services/prioritization.service.ts) *(Thêm mới)*: HTTP client gọi các endpoint cấu hình BWM, preview LP, lấy việc, xếp hạng và áp dụng.
13. [`frontend/projectmgmt-web/src/app/core/services/prioritization.service.spec.ts`](../frontend/projectmgmt-web/src/app/core/services/prioritization.service.spec.ts) *(Thêm mới)*: Vitest unit test xác nhận các route HTTP `GET config`, `POST bwm-preview`, `POST rank`, `POST apply`.
14. [`frontend/projectmgmt-web/src/app/core/services/ai-agent.service.ts`](../frontend/projectmgmt-web/src/app/core/services/ai-agent.service.ts) *(Cập nhật)*: Bổ sung `rawBusinessValue`, `rawTimeCriticality`, `rawRiskReduction`, `topsisPriorityScore`, `topsisRank` vào `ProposedTaskDto`, và `appliedBwmWeights`, `bwmConsistencyRatio` vào `AiSprintProposalDto`.
15. [`frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.ts`](../frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.ts) *(Thêm mới)*: Logic modal 2 tab (Bảng xếp hạng TOPSIS & Cấu hình BWM), bộ nạp 4 task giải tay đối chứng, kiểm soát RBAC (`canManageConfig`, `canApplyRanking`).
16. [`frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.html`](../frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.html) *(Thêm mới)*: Giao diện bảng ma trận chỉnh tay Fibonacci, hiển thị $P_i$, $S^+ / S^-$, `WSJF Rank`, dải ổn định Kendall's $\tau$ và phần mở rộng ma trận chi tiết giải tay `||C_j||`, `A+`, `A-`, `r -> v` (sử dụng 100% Material Symbols Outlined).
17. [`frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.scss`](../frontend/projectmgmt-web/src/app/features/backlog/components/priority-ranking-modal/priority-ranking-modal.scss) *(Thêm mới)*: Stylesheet responsive hỗ trợ cuộn ngang an toàn trên màn hình hẹp.
18. [`frontend/projectmgmt-web/src/app/features/backlog/backlog-page.ts`](../frontend/projectmgmt-web/src/app/features/backlog/backlog-page.ts) *(Cập nhật)*: Import `PriorityRankingModalComponent`, quản lý tín hiệu `showPriorityRankingModal` và làm mới Backlog khi áp dụng xong.
19. [`frontend/projectmgmt-web/src/app/features/backlog/backlog-page.html`](../frontend/projectmgmt-web/src/app/features/backlog/backlog-page.html) *(Cập nhật)*: Gắn nút **Xếp hạng TOPSIS** trên toolbar và mount `<app-priority-ranking-modal>`.
20. [`frontend/projectmgmt-web/src/app/features/backlog/components/ai-decompose-modal/ai-decompose-modal.html`](../frontend/projectmgmt-web/src/app/features/backlog/components/ai-decompose-modal/ai-decompose-modal.html) *(Cập nhật)*: Hiển thị metric pill `BWM CR` ở thanh tóm tắt Sprint và huy hiệu `#rank · P_i` ở cột **Ưu tiên** từng dòng đề xuất.

### 3.5. Nhóm Tài Liệu Đồng Bộ Hệ Thống AI (`docs`)
21. [`docs/ai/07-xep-hang-uu-tien-bwm-topsis.md`](ai/07-xep-hang-uu-tien-bwm-topsis.md) *(Thêm mới)*: Chuyên đề 7 trình bày bài toán, công thức, sơ đồ kiến trúc và số liệu giải tay BWM + TOPSIS.
22. [`docs/ai/README.md`](ai/README.md) *(Cập nhật)*: Đồng bộ bản đồ chuyên đề và bảng tra cứu mã nguồn Chuyên đề 7.
23. [`docs/ai/CAM-NANG-TOAN-DIEN-MODULE-AI.md`](ai/CAM-NANG-TOAN-DIEN-MODULE-AI.md) *(Cập nhật)*: Đồng bộ mục lục, sơ đồ tổng quan, Phần VIII và bảng tổng hợp mã nguồn.
24. `docs/BAO-CAO-CHI-TIET-TASK-1-XEP-HANG-UU-TIEN-BWM-TOPSIS.md` *(Báo cáo này — Thêm mới)*: Báo cáo tổng kết chi tiết Task 1, phạm vi công việc và toàn bộ kết quả kiểm chứng.

---

## 4. KẾT QUẢ ĐỐI CHỨNG GIẢI TAY & KIỂM CHỨNG THỰC TẾ

### 4.1. Đối chứng Bài giải tay Chuẩn (Golden Benchmark)
Với bộ so sánh mặc định $B = \text{BusinessValue}$, $W = \text{StoryPoints}$, $A_B = (1, 2, 3, 6)$, $A_W = (6, 4, 2, 1)$:
- **Kết quả BWM LP**: $\mathbf{w}^* = (0.4875,\; 0.2625,\; 0.1750,\; 0.0750)$, $\xi^* = 0.0375$, $CR^I = \frac{2}{30} \approx 0.0667 \le 0.10$ (nhất quán đạt chuẩn, thời gian giải LP đo trên trình duyệt `0.096 ms`).
- **Kết quả TOPSIS 4 công việc mẫu**:
  - **#1 (`DEMO-2`) Cổng thanh toán VNPay** `(13, 5, 8, 8)`: $P_2 = 0.7837 \rightarrow$ `Highest`
  - **#2 (`DEMO-1`) Đăng nhập & JWT Rotation** `(8, 8, 5, 3)`: $P_1 = 0.5873 \rightarrow$ `High`
  - **#3 (`DEMO-3`) Xuất báo cáo PDF/Excel** `(5, 3, 2, 2)`: $P_3 = 0.2133 \rightarrow$ `Low`
  - **#4 (`DEMO-4`) Refactor log hệ thống cũ** `(3, 2, 3, 5)`: $P_4 = 0.0750 \rightarrow$ `Low`
- **Kiểm chứng độ ổn định trước nhiễu Story Points (+1 bậc Fibonacci trên `DEMO-1`: SP 3 -> 5)**:
  - **TOPSIS**: Thứ tự không đổi -> **Kendall's $\tau = 1.0000$**.
  - **WSJF**: Đảo vị trí `DEMO-1` và `DEMO-3` -> **Kendall's $\tau = 0.6667$**.

### 4.2. Tổng hợp Kết quả Kiểm thử Tự động & Sống

| Hạng mục kiểm chứng | Phạm vi & Cách thực hiện | Kết quả quan sát được |
| :--- | :--- | :--- |
| **Backend xUnit (`BwmTopsis` + toàn bộ AI)** | `dotnet test` với bộ lọc toàn bộ test AI & `BwmTopsisPrioritizationTests` | **1783 / 1783 passed** (`Failed: 0, Skipped: 0`, 6 giây) |
| **Frontend Build (`ng build`)** | Biên dịch Angular production bundle (`--configuration production`) | **Thành công (`0` lỗi)** (có 1 cảnh báo CSS budget cũ ở `ai-decompose-modal.scss`: `50.22 kB`) |
| **Frontend ESLint (File mới/sửa)** | Kiểm tra lint riêng 5 file/template mới tạo & chỉnh sửa cho Task 1 | **0 lỗi, 0 cảnh báo** *(toàn repo gốc có sẵn 97 lỗi ở file khác từ trước)* |
| **Frontend Vitest (`PrioritizationService`)** | Chạy spec HTTP client cho `prioritization.service.ts` | **1 / 1 passed** *(toàn bộ 42 spec cũ có sẵn 5 spec fail không liên quan Task 1)* |
| **Live REST API & Ghi MySQL (`localhost:5083`)** | Kiểm tra `/health/live`, `GET/PUT config`, `POST bwm-preview`, `GET tasks`, `POST rank`, và test ghi thật `POST .../apply` trên issue tạm `TEST-26` (sau đó xóa `TEST-26`) | `200 OK`; `ProjectBwmConfig` & `IssuePriorityCriteria` lưu thành công vào MySQL; `TEST-26` cập nhật đúng priority `Urgent` |
| **E2E Trình duyệt thật (`localhost:4200`)** | Khởi động lại `ng serve` sạch cache, mở `/for-you` -> `/backlog`, mở modal **Xếp hạng TOPSIS**, nạp mẫu giải tay, mở bảng $R, V, A^+, A^-$, thử tab BWM, chạy **Trợ Lý AI** sinh đề xuất 3 việc (Gemini + 5 MCP) | **Pass 100%**, 0 Vite overlay lỗi, 0 HTTP error; UI hiển thị chuẩn `BWM CR 0.067` và badge `#1 · 0.72` / `#2 · 0.64` / `#3 · 0.13` |

---

## 5. PHẠM VI CHƯA TRIỂN KHAI (CÁC TASK TIẾP THEO CỦA NHÓM)

Báo cáo này chỉ bao phủ trọn vẹn **Task 1: Bài toán Xếp hạng Ưu tiên (BWM + TOPSIS)**. Hai bài toán còn lại trong lộ trình AI của nhóm chưa được triển khai ở đợt này:
- **Task 2**: Ước lượng Story Point bằng **LightGBM + Embedding + Metadata**.
- **Task 3**: Điều phối & phân công nhân sự tối ưu bằng **Google OR-Tools CP-SAT**.
