# CHUYÊN ĐỀ 9: BÀI TOÁN ƯỚC LƯỢNG STORY POINT (LIGHTGBM → WEIGHTED KNN → LLM)

> Bài toán còn lại trong 3 bài toán lớp Symbolic của module AI. Trong chuỗi xử lý, nó nằm **giữa** bước bóc tách task (LLM + RAG + MCP) và hai bài toán đã có: Xếp hạng ưu tiên BWM + TOPSIS (Chuyên đề 7) và Điều phối nhân sự CP-SAT (Chuyên đề 8).

---

## 1. Bài toán & lý do cần

**Đầu vào:** một task mới gồm tiêu đề, mô tả, loại việc, số tiêu chí nghiệm thu (AC) và số việc con.
**Đầu ra:** Story Point thuộc dãy Fibonacci {1, 2, 3, 5, 8, 13}, kèm tên phương pháp đã dùng và số liệu trung gian để giải thích.

Nếu để LLM tự chấm Story Point thì có 3 vấn đề:

1. **Chạy lại cho kết quả khác:** cùng một task, gọi hai lần có thể ra 3 rồi 5.
2. **Bị đánh lừa bởi độ dài văn bản:** mô tả dài nhưng việc đơn giản thì bị chấm cao, còn một dòng ngắn đụng vào kiến trúc lõi lại bị chấm thấp.
3. **Không học từ dữ liệu của chính đội:** mỗi đội có "thước đo" Story Point riêng, LLM không biết thước đo đó.

Story Point lại là đầu vào của 2 bài toán sau, nên sai ở đây kéo theo sai ở cả hai:

- **TOPSIS** dùng SP làm tiêu chí chi phí (Cost).
- **CP-SAT** quy đổi SP thành giờ: giờ = ⌈SP × velocity⌉.

## 2. Kiến trúc

```mermaid
flowchart LR
    A[Trợ Lý AI bóc tách task<br/>LLM đề xuất storyPoints] --> B[StoryPointEstimationService<br/>nạp task Done của dự án]
    B --> C{HybridStoryPointEstimator<br/>N = số task lịch sử}
    C -- "N ≥ 200" --> D[LightGBM<br/>ML.NET hồi quy]
    C -- "20 ≤ N < 200 và cos max ≥ 0.30" --> E[Weighted KNN<br/>TF-IDF cosine]
    C -- "còn lại" --> F[LlmFallback<br/>giữ số AI đề xuất]
    D & E & F --> G[Làm tròn Fibonacci]
    G --> H[BWM + TOPSIS] --> I[CP-SAT]
```

| Thành phần | Vai trò | File |
|---|---|---|
| `StoryPointHistoryItem`, `StoryPointQuery`, `StoryPointEstimate`, `StoryPointEstimationOptions` | Hợp đồng dữ liệu bất biến (record) | `ProjectMgmt.Modules.Planning/Domain/Estimation/EstimationContracts.cs` |
| `TfIdfIndex` | Tách từ, tính IDF, vector TF-IDF, cosine | `ProjectMgmt.Modules.Planning/Application/Estimation/TfIdfIndex.cs` |
| `HybridStoryPointEstimator` | Định tuyến 3 tầng, Weighted KNN, làm tròn Fibonacci | `ProjectMgmt.Modules.Planning/Application/Estimation/HybridStoryPointEstimator.cs` |
| `LightGbmStoryPointModel` | Train và dự báo LightGBM (`Microsoft.ML.LightGbm`) | `ProjectMgmt.Modules.Planning/Application/Estimation/LightGbmStoryPointModel.cs` |
| `StoryPointEstimationService` | Đọc task đã xong từ MySQL, gắn kết quả vào đề xuất AI | `ProjectMgmt.Solution/Services/Ai/StoryPointEstimationService.cs` |
| `AiSprintDecompositionService.ApplyStoryPointEstimationAsync` | Chạy **trước** TOPSIS và CP-SAT trong đường ống Trợ Lý AI | `ProjectMgmt.Solution/Services/Ai/AiSprintDecompositionService.cs` |
| `StoryPointEstimationController` | API `status`, `story-points`, `sandbox` | `ProjectMgmt.Solution/Controllers/StoryPointEstimationController.cs` |
| Nhãn `GBM` / `KNN` / `AI` cạnh ô SP | Hiển thị phương pháp, rê chuột để xem lý do | `frontend/.../ai-decompose-modal/ai-decompose-modal.html` |

**Dữ liệu học (lịch sử):** các task của **cùng dự án** thỏa đủ các điều kiện sau. Lấy tối đa 2.000 task gần nhất.
- Trạng thái thuộc nhóm hoàn thành (`IsDone` hoặc `Category = Done`).
- Chưa bị xóa.
- 0 < SP ≤ 21 (loại giá trị ngoại lai).
- Không phải Epic hay Sub-task, vì hai loại này có thang điểm khác task chính.

**Khi người dùng tinh chỉnh (refine):** task đã có từ lượt trước giữ nguyên SP, vì người dùng có thể đã sửa tay. Chỉ task mới sinh mới được ước lượng. Nếu người dùng tự sửa ô SP trên giao diện thì nhãn phương pháp bị xóa.

## 3. Công thức

### 3.1. Tách từ & TF-IDF

- **Tách từ:** đưa về chữ thường, tách tại mọi ký tự không phải chữ/số, bỏ token dài 1 ký tự. Tiếng Việt giữ dấu, mỗi âm tiết là một token ("đăng", "nhập").
- Văn bản của một task = tiêu đề + " " + mô tả.

$$\text{idf}(t) = \ln\frac{1 + N}{1 + \text{df}(t)} + 1, \qquad w_{t,d} = \text{tf}(t,d) \cdot \text{idf}(t)$$

- $N$ = số task lịch sử.
- $\text{df}(t)$ = số task lịch sử có chứa từ $t$.
- $\text{tf}$ = số lần từ xuất hiện trong văn bản.
- Từ chưa từng gặp trong lịch sử có $\text{df} = 0$. Nó **vẫn được tính vào độ dài vector** của task mới, nên task mới chứa nhiều từ lạ sẽ có cosine thấp hơn.

$$\cos(q, d) = \frac{\sum_t w_{t,q}\, w_{t,d}}{\lVert q \rVert \cdot \lVert d \rVert}$$

### 3.2. Weighted KNN

1. **Chọn ứng viên:** ưu tiên các task lịch sử cùng loại việc (Story/Task/Bug). Nếu không có task nào cùng loại thì xét tất cả.
2. **Chọn láng giềng:** lấy Top-$K$ ($K = 5$) task có cosine > 0. Hai task cosine bằng nhau thì task đứng trước trong lịch sử được chọn trước.
3. **Tính trung bình có trọng số bình phương:**

$$\hat{y} = \frac{\sum_{k} s_k^2 \cdot y_k}{\sum_k s_k^2}$$

Bình phương độ giống làm láng giềng rất giống áp đảo láng giềng chỉ hơi giống.

### 3.3. Làm tròn Fibonacci

Lấy số gần nhất trong {1, 2, 3, 5, 8, 13}.
- Nếu $\hat{y}$ cách đều 2 số thì lấy **số lớn hơn**, để ước lượng an toàn.
- $\hat{y} \le 1$ thì ra 1; $\hat{y} > 13$ thì ra 13.

| $\hat{y}$ | 0.2 | 1.5 | 4.0 | 4.0457 | 6.5 | 10.5 | 40 |
|---|---|---|---|---|---|---|---|
| SP | 1 | 2 (cách đều) | 5 (cách đều) | 5 | 8 (cách đều) | 13 (cách đều) | 13 |

### 3.4. LightGBM (khi N ≥ 200)

Mô hình hồi quy cây tăng cường (Microsoft, 2017) chạy qua ML.NET, dùng 9 đặc trưng:

| # | Đặc trưng |
|---|---|
| 0–3 | One-hot loại việc: Story / Task / Bug / khác |
| 4 | Số tiêu chí nghiệm thu |
| 5 | Số việc con |
| 6 | Số từ của tiêu đề |
| 7 | Số từ của mô tả |
| 8 | **KnnPrior** = Weighted KNN TF-IDF, không áp ngưỡng |

- **KnnPrior** là kênh đưa nội dung văn bản vào mô hình. Khi train, KnnPrior của mỗi dòng tính kiểu *leave-one-out* (bỏ chính dòng đó) để mô hình không "nhìn thấy" nhãn của chính nó.
- **Tham số:** `NumberOfLeaves = 8`, `MinimumExampleCountPerLeaf = 5`, `LearningRate = 0.1`, `NumberOfIterations = 100`, `Seed = 42`, `NumberOfThreads = 1`. Seed cố định và chạy 1 luồng nên train lại trên cùng dữ liệu luôn ra cùng kết quả.
- Đầu ra liên tục được làm tròn Fibonacci như mục 3.3.

### 3.5. Luật định tuyến

| Điều kiện | Tầng | Ghi chú |
|---|---|---|
| N ≥ 200 và train LightGBM thành công | **LightGBM** | Nếu train lỗi (ví dụ thiếu thư viện native) thì xuống tầng KNN |
| N ≥ 20 và cosine lớn nhất ≥ 0.30 | **WeightedKNN** | |
| Còn lại | **LlmFallback** | Giữ số LLM đề xuất (làm tròn Fibonacci). LLM không đề xuất thì dùng 3 |

## 4. So với tài liệu thiết kế gốc của nhóm

| Tài liệu gốc | Cài đặt thực tế | Lý do |
|---|---|---|
| Embedding 768 chiều + PCA 32 chiều | TF-IDF cosine | Không cần API key hay chi phí; chạy lại luôn ra cùng kết quả; **giải tay được** |
| Ngưỡng cosine KNN 0.75 | 0.30 | 0.75 là ngưỡng cho embedding. Cosine TF-IDF thấp hơn ở cùng mức giống nhau, nên cần đo lại trên dữ liệu thật |
| Lọc láng giềng theo SkillTag | Lọc theo loại việc (Story/Task/Bug) | Task đề xuất chưa có SkillTag ổn định; loại việc thì luôn có |
| Hàm mất mát Huber/MAE | Hồi quy L2 mặc định của ML.NET LightGBM | ML.NET không cho chọn objective của hồi quy LightGBM. Ảnh hưởng của ngoại lai được hạn chế bằng cách loại SP > 21 |
| Tầng LLM Few-shot riêng | Dùng luôn số SP mà LLM đã đề xuất trong lượt bóc tách | Không tốn thêm một lần gọi LLM |

## 5. Bài giải tay chuẩn (đối chiếu với hệ thống)

**Đề:** 5 task lịch sử, tất cả là Story, chỉ có tiêu đề. Ví dụ hạ ngưỡng `MinHistoryForKnn` xuống 5 để vừa sức giải tay; mọi công thức giữ nguyên.

| Task | Tiêu đề | SP thật |
|---|---|---|
| H1 | Đăng nhập bằng email | 3 |
| H2 | Đăng nhập bằng Google | 5 |
| H3 | Xuất báo cáo Excel | 8 |
| H4 | Quên mật khẩu qua email | 3 |
| H5 | Thanh toán VNPay | 13 |

**Task mới Q:** "Đăng nhập bằng Google và email" (LLM đề xuất 8 SP).

**Bước 1 — Tách từ.** Q = {đăng, nhập, bằng, google, và, email}.
- H1 = {đăng, nhập, bằng, email}
- H2 = {đăng, nhập, bằng, google}
- H3 = {xuất, báo, cáo, excel}
- H4 = {quên, mật, khẩu, qua, email}
- H5 = {thanh, toán, vnpay}

**Bước 2 — IDF** với N = 5, nên tử số là $1 + N = 6$:

| Từ | df | idf = ln(6/(1+df)) + 1 | idf² |
|---|---|---|---|
| đăng, nhập, bằng, email | 2 | ln 2 + 1 = **1.6931** | 2.8667 |
| google, xuất, báo, cáo, excel, quên, mật, khẩu, qua, thanh, toán, vnpay | 1 | ln 3 + 1 = **2.0986** | 4.4042 |
| và (chưa gặp) | 0 | ln 6 + 1 = **2.7918** | 7.7939 |

**Bước 3 — Độ dài vector.** Mỗi từ xuất hiện 1 lần nên tf = 1 và trọng số = idf.
- $\lVert q\rVert^2 = 4 \times 2.8667 + 4.4042 + 7.7939 = 23.6651$, nên $\lVert q\rVert = 4.8647$.
- $\lVert H1\rVert = \sqrt{4 \times 2.8667} = 3.3863$
- $\lVert H2\rVert = \sqrt{3 \times 2.8667 + 4.4042} = 3.6062$
- $\lVert H4\rVert = \sqrt{4 \times 4.4042 + 2.8667} = 4.5259$

**Bước 4 — Cosine.** Tích vô hướng chỉ cộng trên các từ chung:

| Task | Từ chung | Tích vô hướng | cos = tích / (‖q‖·‖d‖) | s² |
|---|---|---|---|---|
| H1 | đăng, nhập, bằng, email | 4 × 2.8667 = 11.4670 | 11.4670 / (4.8647 × 3.3863) = **0.6961** | 0.4846 |
| H2 | đăng, nhập, bằng, google | 3 × 2.8667 + 4.4042 = 13.0044 | 13.0044 / (4.8647 × 3.6062) = **0.7413** | 0.5495 |
| H3 | — | 0 | 0 | — |
| H4 | email | 2.8667 | 2.8667 / (4.8647 × 4.5259) = **0.1302** | 0.0170 |
| H5 | — | 0 | 0 | — |

> Mẹo giải nhanh: H1 và H2 có mọi từ đều nằm trong Q, nên tích vô hướng = ‖d‖². Khi đó cos = ‖d‖ / ‖q‖, tức 3.3863 / 4.8647 và 3.6062 / 4.8647.

**Bước 5 — Định tuyến.** N = 5 ≥ 5 (ngưỡng đã hạ cho ví dụ). Cosine lớn nhất 0.7413 ≥ 0.30, nên dùng **Weighted KNN**. Có 3 láng giềng cosine > 0 (ít hơn K = 5): H2, H1, H4.

**Bước 6 — Trung bình có trọng số:**

$$\hat{y} = \frac{0.5495 \times 5 + 0.4846 \times 3 + 0.0170 \times 3}{0.5495 + 0.4846 + 0.0170} = \frac{4.2521}{1.0510} = 4.0457$$

**Bước 7 — Làm tròn:** |4.0457 − 3| = 1.0457 và |5 − 4.0457| = 0.9543, nên **SP = 5**.

**Đối chứng tầng LLM:** cùng đề nhưng dùng ngưỡng mặc định (N tối thiểu = 20). Vì N = 5 < 20 nên chạy **LlmFallback**: giữ 8 SP của LLM. Nếu LLM không đề xuất số nào thì ra 3.

### Cách đối chiếu với hệ thống

1. **Unit test:** chạy `dotnet test ProjectMgmt.Tests --filter "FullyQualifiedName~StoryPointEstimationTests"`. Test `WeightedKnnMatchesHandCalculation` khóa đúng từng số ở trên, gồm cosine, s², ŷ và SP, tới 4 chữ số thập phân.
2. **API sandbox:** đăng nhập rồi gọi `POST /api/projects/{projectId}/estimation/sandbox` với body là file [`samples/story-point-sandbox-giai-tay.json`](./samples/story-point-sandbox-giai-tay.json). Phản hồi trả `method = "WeightedKNN"`, `storyPoints = 5`, `rawValue = 4.0457…` và danh sách `neighbors` kèm `similarity` và `weight`. Muốn kiểm đề khác thì sửa file JSON rồi gọi lại.

## 6. API & phân quyền

| Phương thức | Route | Quyền | Ghi chú |
|---|---|---|---|
| GET | `/api/projects/{projectId}/estimation/status` | Thành viên dự án | Số task lịch sử và tầng mặc định sẽ dùng |
| POST | `/api/projects/{projectId}/estimation/story-points` | Thành viên dự án | Ước lượng tối đa 100 task dựa trên lịch sử thật trong DB |
| POST | `/api/projects/{projectId}/estimation/sandbox` | Thành viên dự án | Chạy trên lịch sử tự nhập (tối đa 500 task), dùng để giải tay |

- Cả 3 API **chỉ đọc**, không ghi DB.
- Người không có quyền nhận 403 với mã `PROJECT_PERMISSION_DENIED`.
- Đầu vào sai nhận 400 với mã `INVALID_ESTIMATION_INPUT`.
- SP chỉ được lưu vào DB khi người dùng **áp dụng đề xuất** của Trợ Lý AI, theo luồng có sẵn.

## 7. Kiểm thử (`ProjectMgmt.Tests/Services/StoryPointEstimationTests.cs`)

| Test | Kiểm điều gì |
|---|---|
| `WeightedKnnMatchesHandCalculation` | Khớp bài giải tay mục 5 |
| `SandboxSampleInDocsReproducesHandCalculation` | File JSON mẫu của API sandbox cho cùng kết quả |
| `TfIdfIdfValuesMatchHandCalculation` | IDF với df = 2, 1, 0 |
| `FallsBackToLlmWhenHistoryIsTooSmall` | N < 20 thì giữ số LLM, không có thì ra 3 |
| `FallsBackToLlmWhenNoHistoryTaskIsSimilarEnough` | N ≥ 20 nhưng không có task cũ giống thì xuống tầng LLM |
| `KnnPrefersNeighborsOfTheSameIssueType` | Bug chỉ học từ Bug |
| `SnapsToNearestFibonacciRoundingTiesUp` | Quy tắc làm tròn và trường hợp cách đều |
| `UsesLightgbmWithEnoughHistoryAndIsDeterministic` | 240 task thì dùng LightGBM, học đúng quy luật, chạy 2 lần cùng kết quả |
| `ServiceLearnsOnlyFromDoneTasksAndKeepsTasksFromPreviousTurn` | Chỉ học từ task Done (bỏ Epic, việc con, task đã xóa); giữ SP của task từ lượt trước |

## 8. Câu hỏi phản biện thường gặp

**Câu 1: Sao không để Gemini chấm luôn Story Point?**

Gemini vẫn đề xuất SP, nhưng đó chỉ là **tầng cuối** khi dự án chưa đủ dữ liệu. Khi đã có từ 20 task xong, hệ thống học theo thước đo của chính đội:
- KNN cho kết quả giải thích được, vì chỉ rõ task nào giống và giống bao nhiêu.
- Chạy lại luôn ra cùng một số, LLM thì không.

**Câu 2: Vì sao trọng số là s² mà không phải s?**

Bình phương khuếch đại khác biệt. Ở bài giải tay, H4 có cosine 0.13, chỉ bằng 18% của H2 (0.74). Nhưng trọng số s² của H4 (0.017) chỉ bằng 3% của H2 (0.55). Task gần như không liên quan gần như không kéo được kết quả.

**Câu 3: Dự án mới chưa có dữ liệu thì sao (cold start)?**

Dưới 20 task thì dùng số LLM. Từ 20 task và có task đủ giống thì dùng KNN. Từ 200 task thì train LightGBM. Ngoài ra, LightGBM lỗi thì tự xuống KNN, KNN không đủ giống thì xuống LLM.

**Câu 4: LightGBM có giải tay được không?**

Không giải tay toàn bộ được, vì 100 cây cộng dồn. Phần giải thích được gồm:
- 9 đặc trưng đầu vào.
- Đặc trưng KnnPrior, tính được bằng tay như mục 5.
- Seed cố định, nên kết quả tái lập được.

Vì vậy khi bảo vệ nên giải tay ở tầng KNN; tầng LightGBM thì chứng minh bằng test.

**Câu 5: Vì sao đặt ngưỡng cosine là 0.30?**

Tài liệu gốc dùng 0.75 cho embedding ngữ nghĩa. TF-IDF chỉ đếm từ trùng, nên cùng mức giống nhau thì cho cosine thấp hơn. Ngưỡng nằm trong `StoryPointEstimationOptions` và cần hiệu chỉnh lại khi có dữ liệu Jira thật.

## 9. Hạn chế

- **TF-IDF không hiểu từ đồng nghĩa.** Ví dụ "đăng nhập" và "login" bị coi là khác nhau. Có thể nâng cấp lên embedding mà không phải đổi hợp đồng dữ liệu.
- **LightGBM được train lại mỗi lần gọi.** Đo trên máy dev: 2.000 task lịch sử (mô tả 30 từ) và 10 task mới mất khoảng **2,4 giây**. Phần lớn thời gian là tính KnnPrior leave-one-out, độ phức tạp O(N²). So với độ trễ gọi LLM thì vẫn chấp nhận được (có ghi `shortcut:` trong code). Dự án lớn hơn thì nên cache mô hình theo dự án.
- **Chưa có benchmark MAE trên bộ dữ liệu Jira/TAWOS** như tài liệu thiết kế đề xuất.
- **Việc con không được ước lượng,** vẫn giữ SP do LLM đề xuất.
