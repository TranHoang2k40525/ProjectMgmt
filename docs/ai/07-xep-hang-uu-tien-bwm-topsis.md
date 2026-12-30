# CHUYÊN ĐỀ 7: BÀI TOÁN XẾP HẠNG ƯU TIÊN ĐA TIÊU CHÍ (BWM + TOPSIS)

---

## 1. Bối cảnh & Mục tiêu Nghiệp vụ

Trong quản lý dự án Scrum Agile, việc quyết định thứ tự ưu tiên công việc trong Product Backlog và Sprint Planning thường gặp xung đột giữa các tiêu chí:
- **Tính năng đem lại giá trị kinh doanh cao** hoặc **rất gấp** nhưng đòi hỏi **nhiều công sức (Story Points lớn)** hoặc **rủi ro kỹ thuật cao**.
- Nếu chỉ xếp hạng cảm tính (`High`, `Medium`, `Low`) hoặc dùng tỷ số tuyến tính đơn giản như **WSJF** (`(Giá trị + Cấp bách + Giảm rủi ro) / Story Points`), một hạng mục có `StoryPoints = 1` dễ thổi phồng điểm số một cách bất hợp lý hoặc nhạy cảm quá mức với sai số ước lượng (`rank reversal`).

Hệ thống triển khai mô hình **Ra quyết định Đa tiêu chí (MCDM - Multi-Criteria Decision Making)** kết hợp hai phương pháp chuẩn mực:
1. **BWM (Best-Worst Method — Jafar Rezaei, 2015)**: Tìm bộ trọng số tối ưu $\mathbf{w}^* = (w_1, w_2, w_3, w_4)$ cho 4 tiêu chí Scrum chỉ với $2n - 3 = 5$ cặp so sánh có ý nghĩa và kiểm định tính nhất quán thông qua chỉ số $CR^I$.
2. **TOPSIS (Technique for Order of Preference by Similarity to Ideal Solution — Hwang & Yoon, 1981)**: Chuẩn hóa vector, nhân trọng số BWM, xác định cực lý tưởng tốt $A^+$ và cực lý tưởng xấu $A^-$, tính khoảng cách Euclid đa chiều $S_i^+, S_i^-$ và chỉ số tương đồng $P_i \in [0, 1]$ để xếp hạng công việc khách quan.

---

## 2. Bộ Tiêu chí Đánh giá & Thang đo

Hệ thống cố định 4 tiêu chí cốt lõi bám sát cấu trúc dữ liệu Scrum:

| Mã tiêu chí | Tên Tiếng Việt | Chiều tác động | Thang điểm chuẩn | Ý nghĩa nghiệp vụ |
| :--- | :--- | :--- | :--- | :--- |
| `BusinessValue` ($C_1$) | Giá trị nghiệp vụ | Lợi ích (`Benefit` - Càng lớn càng tốt) | Dãy Fibonacci (`1, 2, 3, 5, 8, 13, 21`) | Giá trị mang lại cho khách hàng, doanh thu hoặc mục tiêu sản phẩm |
| `TimeCriticality` ($C_2$) | Tính cấp bách | Lợi ích (`Benefit` - Càng lớn càng tốt) | Dãy Fibonacci (`1, 2, 3, 5, 8, 13, 21`) | Mức độ khẩn cấp theo deadline, SLA, phụ thuộc Sprint hoặc cam kết khách hàng |
| `RiskReduction` ($C_3$) | Giảm thiểu rủi ro / Cơ hội | Lợi ích (`Benefit` - Càng lớn càng tốt) | Dãy Fibonacci (`1, 2, 3, 5, 8, 13, 21`) | Mức độ giảm nợ kỹ thuật, vá lỗ hổng bảo mật hoặc mở khóa nghiệp vụ |
| `StoryPoints` ($C_4$) | Công sức thực hiện (SP) | Chi phí (`Cost` - Càng nhỏ càng tốt) | Dãy Fibonacci (`1, 2, 3, 5, 8, 13, 21`) | Độ phức tạp và effort thực thi lấy trực tiếp từ Story Points của công việc |

---

## 3. Kiến trúc Thuật toán & Quy trình Xử lý

### 3.1. Sơ đồ Kiến trúc Luồng Xử lý (Architectural Purity)

```mermaid
flowchart TD
    PO["Product Owner / Scrum Master\n(Chọn Tiêu chí Tốt nhất & Kém nhất)"] --> BWM_IN["Thiết lập Cặp So Sánh BWM\n(Thang Saaty 1..9)"]
    BWM_IN --> LP_SOLVER["Bộ Giải Quy Hoạch Tuyến Tính BWM\n(Tối ưu Trọng số & Tỉ số Nhất quán)"]
    LP_SOLVER --> CFG_STORE["Kho Lưu Trữ Cấu Hình Dự Án\n(Trọng số BWM & Chỉ số Tiêu chí Công việc)"]

    TASK_SRC["Danh Sách Công Việc Mục Tiêu\n(Product Backlog, Sprint hoặc Đề xuất AI)"] --> MATRIX["Xây Dựng Ma Trận Quyết Định\n(4 Tiêu Chí Cốt Lõi)"]
    CFG_STORE --> MATRIX
    MATRIX --> NORM["Chuẩn Hóa Vector & Nhân Trọng Số BWM"]
    NORM --> IDEAL["Xác Định Cực Lý Tưởng Tốt & Lý Tưởng Xấu"]
    IDEAL --> DIST["Tính Khoảng Cách Euclid & Điểm Tương Đồng TOPSIS"]
    DIST --> STAB["Kiểm Chứng Độ Ổn Định Thứ Hạng & So Sánh Baseline"]
    STAB --> RESULT["Bảng Xếp Hạng Minh Bạch & Ánh Xạ Mức Ưu Tiên"]

    AI_PIPE["Đường Ống Trợ Lý AI Phân Rã Sprint"] --> MATRIX
    AI_PIPE --> CFG_STORE
```

### 3.2. Mô hình Toán học Từng Bước

#### Bước 1 — Giải trọng số BWM tuyến tính (Linear BWM LP)
Product Owner chọn tiêu chí quan trọng nhất $B$ (mặc định `BusinessValue`) và ít quan trọng nhất $W$ (mặc định `StoryPoints`), nhập vector $A_B = (a_{B1}, \dots, a_{Bn})$ với $a_{BB} = 1$ và $A_W = (a_{1W}, \dots, a_{nW})^T$ với $a_{WW} = 1$ trên thang Saaty $1..9$:

$$\min \xi^L$$

Với các ràng buộc:
- $|w_B - a_{Bj} w_j| \le \xi^L, \quad \forall j$
- $|w_j - a_{jW} w_W| \le \xi^L, \quad \forall j$
- $\sum_{j=1}^{n} w_j = 1, \quad w_j \ge 0, \quad \xi^L \ge 0$

Bài toán quy hoạch tuyến tính trên gồm $n+1$ biến $(w_1, \dots, w_n, \xi^L)$ và $4n - 3$ ràng buộc (tổng cộng 13 bất đẳng thức + 1 đẳng thức chuẩn hóa khi $n=4$), được giải trực tiếp bằng thuật toán **Simplex Hai Pha (Two-Phase Simplex với quy tắc Bland chống lặp)** không phụ thuộc thư viện nhị phân ngoài.

**Kiểm định tính nhất quán đầu vào (Input-Based Consistency Ratio — Rezaei, 2020):**
$$CR^I = \max_{j \neq B, W} \frac{|a_{Bj} \cdot a_{jW} - a_{BW}|}{a_{BW}^2 - a_{BW}} \quad \text{(với } a_{BW} > 1 \text{)}$$
Ngưỡng chấp nhận nhất quán: $CR^I \le 0.10$.

#### Bước 2 — Xếp hạng TOPSIS 6 bước
1. **Chuẩn hóa vector (Vector Normalization):**
   $$r_{ij} = \frac{x_{ij}}{\sqrt{\sum_{k=1}^{m} x_{kj}^2}}$$
   *(Trường hợp đặc biệt: nếu chuẩn cột $\approx 0$, gán $r_{ij} = 0$; nếu chỉ có $m=1$ công việc, $P_1 = 1.0$.)*
2. **Ma trận chuẩn hóa có trọng số:**
   $$v_{ij} = w_j \cdot r_{ij}$$
3. **Xác định cực lý tưởng tốt $A^+$ và cực lý tưởng xấu $A^-$:**
   - Tiêu chí lợi ích ($C_1, C_2, C_3$): $v_j^+ = \max_i v_{ij}$, $v_j^- = \min_i v_{ij}$.
   - Tiêu chí chi phí ($C_4$ - Story Points): $v_j^+ = \min_i v_{ij}$, $v_j^- = \max_i v_{ij}$.
4. **Khoảng cách Euclid đến hai cực:**
   $$S_i^+ = \sqrt{\sum_{j=1}^{n} (v_{ij} - v_j^+)^2}, \qquad S_i^- = \sqrt{\sum_{j=1}^{n} (v_{ij} - v_j^-)^2}$$
5. **Điểm ưu tiên tương đối (Closeness Coefficient):**
   $$P_i = \frac{S_i^-}{S_i^+ + S_i^-}, \quad P_i \in [0, 1]$$
   *(Nếu mọi công việc có chỉ số giống hệt nhau nên $S_i^+ + S_i^- = 0$, hệ thống gán mặc định $P_i = 0.5$ để tránh chia cho `0`.)*
6. **Xếp hạng giảm dần theo $P_i$ & Ánh xạ mức ưu tiên chuẩn ProjectMgmt:**
   - $P_i \ge 0.70 \rightarrow$ `Highest` (hoặc mức cao nhất theo cấu hình dự án đang dùng)
   - $0.50 \le P_i < 0.70 \rightarrow$ `High`
   - $0.30 \le P_i < 0.50 \rightarrow$ `Medium`
   - $P_i < 0.30 \rightarrow$ `Low`

---

## 4. Bộ Dữ Liệu Chuẩn Giải Tay (Hand-Calculation Golden Benchmark)

Bộ thông số mặc định và 4 công việc mẫu dùng để đối chứng giữa kết quả giải tay và phần mềm:

### 4.1. Kết quả BWM mặc định
- $B = \text{BusinessValue}$, $W = \text{StoryPoints}$
- $A_B = (1, 2, 3, 6)$, $A_W = (6, 4, 2, 1)$
- Nghiệm chính xác:
  - $\xi^* = 0.0375$
  - $CR^I = \frac{2}{30} \approx 0.0667 \le 0.10$ (**Đạt nhất quán**)
  - $\mathbf{w}^* = (0.4875,\; 0.2625,\; 0.1750,\; 0.0750)$ ($\sum w_j = 1.0000$)

### 4.2. Kết quả xếp hạng 4 công việc mẫu
| Công việc | $C_1$ BV | $C_2$ TC | $C_3$ RR | $C_4$ SP | $S_i^+$ | $S_i^-$ | $P_i$ | Hạng | Nhãn ưu tiên |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **T2 — Cổng thanh toán VNPay** | 13 | 5 | 8 | 8 | 0.0789 | 0.2856 | **0.7836** | **#1** | `Highest` |
| **T1 — Đăng nhập & JWT Rotation** | 8 | 8 | 5 | 3 | 0.1494 | 0.2127 | **0.5873** | **#2** | `High` |
| **T3 — Xuất báo cáo PDF/Excel** | 5 | 3 | 2 | 2 | 0.2683 | 0.0728 | **0.2134** | **#3** | `Low` |
| **T4 — Refactor log hệ thống cũ** | 3 | 2 | 3 | 5 | 0.3119 | 0.0253 | **0.0750** | **#4** | `Low` |

### 4.3. Chứng minh độ ổn định trước nhiễu ước lượng (Kendall's Tau)
Khi Story Points của `T1` bị ước lượng lệch từ `3` lên `5` và `T3` từ `2` lên `3` (tăng +1 bậc Fibonacci):
- **TOPSIS giữ nguyên 100% thứ tự** (`T2 > T1 > T3 > T4`), tương quan hạng $\tau = 1.0000$.
- **WSJF đảo lộn vị trí giữa `T1` và `T3`**, $\tau \approx 0.6667$.

---

## 5. Tích hợp Toàn diện Trong Hệ thống

### 5.1. Tích hợp Trợ Lý AI Phân rã Sprint (Công việc Cha & Việc con)
- Prompt phân rã Sprint hướng dẫn mô hình AI sinh thêm 3 trường số Fibonacci thô (`rawBusinessValue`, `rawTimeCriticality`, `rawRiskReduction`) cho từng công việc cha lẫn việc con (`subtasks`) — hoặc tự nội suy dựa trên `Priority`, `Type`, nhãn `Rollover` và vai trò kỹ thuật cốt lõi (`Backend`/`DevOps`/`QA`) nếu thiếu.
- Khi Story cha có các việc con và chưa chốt đủ cả 3 tiêu chí cha, hệ thống tổng hợp mức cấp bách/rủi ro/giá trị từ tập việc con (cực đại cho `TimeCriticality` & `RiskReduction`, trung bình kết hợp cực đại cho `BusinessValue`), đồng thời chạy TOPSIS trên **tập việc con toàn Sprint** theo đúng bộ trọng số BWM để gán `TopsisPriorityScore` và `TopsisRank` riêng cho từng việc con trước khi truyền sang OR-Tools CP-SAT (`0.75 * P_con + 0.25 * P_cha`).
- Giao diện Bảng đề xuất AI hiển thị huy hiệu `BWM CR` trên thanh chỉ số Sprint, huy hiệu `#rank · điểm P_i` ở cột độ ưu tiên của **cả công việc cha lẫn từng việc con**, và ghi rõ phân tích BWM-TOPSIS vào `Lý do đề xuất AI & Lý do lựa chọn` trong ngăn kéo chi tiết.

### 5.2. Lưu trữ Bền vững & Phân quyền RBAC
- Hệ thống tự động khởi tạo và quản lý 2 bảng cấu hình trong MySQL:
  - `ProjectBwmConfig`: Lưu vector $A_B$, $A_W$, trọng số giải được $\mathbf{w}^*$, $\xi^*$, $CR^I$, và thông tin người cập nhật theo từng dự án.
  - `IssuePriorityCriteria`: Lưu `BusinessValue`, `TimeCriticality`, `RiskReduction`, `TopsisScore`, `TopsisRank`, và `LastRankedAt` gắn theo khóa chính của từng `Issue`.
- Bảo vệ phân quyền chặt chẽ:
  - Xem cấu hình và tính thử/nháp TOPSIS: thành viên thuộc dự án.
  - Lưu cấu hình BWM cho dự án: yêu cầu `backlog.rank`, `project.settings.manage`, hoặc `sprint.create`.
  - Áp dụng thứ hạng và mức ưu tiên vào Database: bắt buộc đồng thời cả `backlog.rank` và `issue.update` (`403 PROJECT_PERMISSION_DENIED` nếu thiếu quyền), đồng thời cập nhật thứ tự `Position` theo khoảng cách bước nhảy `1000m` tương thích kéo-thả Backlog.

---

## 6. Tham chiếu Mã nguồn & Kiểm thử

| Thành phần | Vai trò | Đường dẫn |
| :--- | :--- | :--- |
| **Domain Contracts** | Mô hình tiêu chí Scrum, cấu trúc yêu cầu/kết quả BWM và TOPSIS | [`PrioritizationContracts.cs`](../../ProjectMgmt.Modules.Planning/Domain/Prioritization/PrioritizationContracts.cs) |
| **BWM LP Solver** | Bộ giải quy hoạch tuyến tính Two-Phase Simplex (quy tắc Bland) & chỉ số $CR^I$ | [`BwmWeightSolver.cs`](../../ProjectMgmt.Modules.Planning/Application/Prioritization/BwmWeightSolver.cs) |
| **TOPSIS Ranker** | Động cơ xếp hạng 6 bước, Baseline WSJF, Kendall's $\tau$ & ánh xạ mức ưu tiên | [`TopsisTaskRanker.cs`](../../ProjectMgmt.Modules.Planning/Application/Prioritization/TopsisTaskRanker.cs) |
| **Prioritization Service** | Lưu trữ cấu hình/chỉ số tiêu chí trong MySQL, xếp hạng & áp dụng vào Backlog | [`ProjectPrioritizationService.cs`](../../ProjectMgmt.Solution/Services/Ai/ProjectPrioritizationService.cs) |
| **Prioritization API** | REST Endpoints cấu hình BWM, preview LP, nạp task theo scope, xếp hạng & áp dụng | [`PrioritizationController.cs`](../../ProjectMgmt.Solution/Controllers/PrioritizationController.cs) |
| **Prioritization DTOs** | Hợp đồng JSON vào/ra API xếp hạng & chi tiết giải tay $R, V, A^+, A^-$ | [`PrioritizationDtos.cs`](../../ProjectMgmt.Solution/Dtos/Ai/PrioritizationDtos.cs) |
| **AI Integration** | Gọi BWM + TOPSIS tự động sau bước phân rã đề xuất Sprint bằng AI | [`AiSprintDecompositionService.cs`](../../ProjectMgmt.Solution/Services/Ai/AiSprintDecompositionService.cs) |
| **Unit Tests** | Bộ kiểm thử đối chứng giải tay, tổng bằng 1, trường hợp biên & ổn định Kendall's $\tau$ | [`BwmTopsisPrioritizationTests.cs`](../../ProjectMgmt.Tests/Services/BwmTopsisPrioritizationTests.cs) |
| **Frontend Service** | Client Angular giao tiếp API cấu hình BWM & điểm TOPSIS (nút kích hoạt thủ công trên thanh công cụ Backlog đã gỡ bỏ vì thuật toán chạy tự động bên trong Trợ Lý AI) | [`prioritization.service.ts`](../../frontend/projectmgmt-web/src/app/core/services/prioritization.service.ts) |
