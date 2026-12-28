# Bug Hunt Report — BulkNotificationSystem

## 1. Phạm vi và bảo vệ nhánh

- Repository: `Admin2cac/thikthp0`
- Nhánh kiểm tra/sửa: `bugfix/bug-hunt-fixes`
- Commit gốc lấy từ `main`: `683489c5dbc036ed7ebdacb4fdcd84db38c00e31`
- Quy tắc: mọi thay đổi và bộ kiểm thử được đẩy lên nhánh riêng. Không sửa trực tiếp `main`, không merge.
- Kiểm tra gần nhất: `f6df5940b7eb4a75ea05f47c39ba8ed9cc3a7bb4`
- `main` vẫn ở commit gốc đã nêu; nhánh bugfix được kiểm tra độc lập.

## 2. Kết quả kiểm thử đầu-cuối thực tế

<details>
<summary>GitHub Actions runs</summary>

- .NET 10 Release build: https://github.com/Admin2cac/thikthp0/actions/runs/52343981031
- Docker Compose E2E: https://github.com/Admin2cac/thikthp0/actions/runs/52343980906
- E2E commit: `f6df5940b7eb4a75ea05f47c39ba8ed9cc3a7bb4`

</details>

**Kết quả hiện tại:** 58/58 assertions đạt, workflow E2E kết thúc thành công. Release build cũng thành công.

Môi trường test được dựng mới bằng Docker Compose với PostgreSQL 16, RabbitMQ, Campaign API và hai Worker. Cuối job, containers, volumes và network test được dọn sạch.

Các nhóm ca đã chạy:

1. API health: PostgreSQL và RabbitMQ cùng kết nối.
2. Recipient validation: thiếu trường, email sai, FullName >150, Email >200, PhoneNumber >30.
3. Recipient race: hai request tạo cùng email đồng thời — chỉ một HTTP 201, request còn lại HTTP 409.
4. Campaign validation: Title >200, Message >2.000, địa chỉ Email/SMS không đúng kênh, RecipientIds không tồn tại, phần tử null trong Recipients.
5. Duplicate destinations: hai địa chỉ giống nhau khác hoa/thường chỉ sinh một Delivery.
6. Status filter không hợp lệ: HTTP 400.
7. Idempotency-Key: gửi hai POST giống nhau cùng một key — hệ thống vẫn sinh hai campaign ID khác nhau (BUG-30).
8. Security probe: GET /recipients không cần xác thực và trả email/số điện thoại người nhận mẫu (SEC-01).
9. SQL injection-shaped input: tiêu đề chứa chuỗi giống SQL injection được lưu như văn bản; bảng Recipients vẫn truy vấn được.
10. Concurrent /start: hai request đồng thời; hai delivery được gửi đúng một lần.
11. SMS happy path: campaign SMS hợp lệ đi đến trạng thái Completed.
12. Batch test: 50/50 delivery hoàn thành, mỗi delivery có AttemptCount = 1.
13. Retry: lần thử tối đa là 3; retry tiếp theo bị chặn.
14. Concurrent retry: hai request retry cùng lúc chỉ tạo một lần thử bổ sung.
15. Poison JSON: message sai định dạng được chuyển vào DLQ.
16. Worker outage: dừng cả hai Worker, các job vẫn ở queue; bật lại một Worker thì job được xử lý.
17. RabbitMQ outage: health trả HTTP 503, start trả HTTP 503; bật lại broker thì Pending được publish lại và hoàn tất.
18. PostgreSQL outage: health trả HTTP 503; sau khi PostgreSQL hoạt động lại API phục hồi.
19. API restart: Campaign API khởi động lại và health trở lại Healthy.
20. Concurrent queue publication: dừng cả hai Worker rồi gọi /start hai lần — chỉ có đúng 2 message cho 2 Delivery; kết quả một HTTP 202 và một HTTP 409.
21. Concurrent retry queue publication: dừng cả hai Worker rồi gọi /retry-failed hai lần — chỉ có đúng 1 message cho 1 Delivery; kết quả một HTTP 202 và một HTTP 409.

Các bài kiểm tra trên xác nhận luồng demo và trạng thái hệ thống. Chúng không chứng minh exactly-once với nhà cung cấp Email/SMS bên ngoài vì sender hiện tại là sender mô phỏng.

## 3. Lỗi đã xác nhận và sửa trên nhánh bugfix

| Mã | Lỗi | Sửa / kết quả |
|---|---|---|
| BUG-01 | Title >200 có thể làm DB insert thất bại | Validation trả HTTP 400; E2E xác nhận |
| BUG-02 | Message >2.000 có thể làm DB insert thất bại | Validation trả HTTP 400; E2E xác nhận |
| BUG-03 | RecipientAddress >200 có thể làm DB insert thất bại | Kiểm tra độ dài trước insert; E2E xác nhận |
| BUG-04 | FullName >150 có thể làm DB insert thất bại | Validation trả HTTP 400; E2E xác nhận |
| BUG-05 | Email sai định dạng được chấp nhận | Kiểm tra MailAddress và đối chiếu địa chỉ; E2E xác nhận |
| BUG-06 | Có thể tạo Recipient trùng email | Chuẩn hóa email và transaction-scoped advisory lock; concurrent test chỉ tạo một bản ghi. DB unique index vẫn cần bổ sung |
| BUG-07 | Status filter không hợp lệ trả HTTP 200 [] | Chỉ chấp nhận Pending/Sent/Failed; E2E xác nhận HTTP 400 |
| BUG-08 | Địa chỉ trùng trong cùng campaign tạo delivery trùng | Khử trùng địa chỉ không phân biệt hoa/thường; E2E xác nhận |
| BUG-09 | Địa chỉ Email được dùng cho kênh Sms | Kiểm tra định dạng theo kênh; E2E xác nhận |
| BUG-10 | Retry vô hạn | Giới hạn tổng số lần thử là 3; E2E xác nhận |
| BUG-11 | Email >200 có thể làm DB insert thất bại | Validation trả HTTP 400; E2E xác nhận |
| BUG-12 | PhoneNumber >30 có thể làm DB insert thất bại | Validation trả HTTP 400; E2E xác nhận |
| BUG-13 | RecipientIds không tồn tại bị âm thầm bỏ qua | Trả HTTP 400; E2E xác nhận |
| BUG-14 / BUG-17 | Publish dở dang làm DB và RabbitMQ lệch trạng thái | Persist Processing/Pending trước publish; hỗ trợ resume Pending. Đã test broker outage/recovery. Đây chưa phải Transactional Outbox |
| BUG-15 / BUG-18 | Hai Worker có thể cùng xử lý một Delivery | PostgreSQL advisory lock theo Delivery và kiểm tra AttemptNumber; các ca duplicate/concurrent E2E đạt |
| BUG-16 | Retry đồng thời có thể publish lặp | API dùng cùng advisory lock với Worker và đọc lại trạng thái sau lock; concurrent retry E2E chỉ tăng AttemptCount một lần |
| BUG-20 | Health chỉ kiểm tra PostgreSQL | Health kiểm tra cả PostgreSQL và RabbitMQ; E2E outage/recovery đạt |
| BUG-21 | Publisher không đợi broker confirms | Bật publisher confirmation tracking; build và E2E publish path đạt |
| BUG-22 | Publisher không cảnh báo message không route được | mandatory=true kết hợp publisher confirms |
| BUG-23 | Worker requeue lỗi bất ngờ vô hạn | NACK requeue=false, định tuyến DLQ; poison JSON E2E đạt |
| BUG-24 | Nhiều API instance có thể seed recipient trùng | Transaction và advisory lock quanh seed check |
| BUG-26 | Container dùng guest/guest khi kết nối RabbitMQ từ xa | Chuyển sang tài khoản notifyapp; Docker E2E kết nối thành công |
| BUG-27 | Các cổng Docker mở trên mọi interface host | Bind cổng đã publish về 127.0.0.1 |
| BUG-28 | Nhiều request dùng chung RabbitMQ IChannel khi publish | Tuần tự hóa thao tác publisher bằng SemaphoreSlim |
| BUG-29 | Recipients:[null] gây NullReferenceException/HTTP 500 | Bỏ qua/reject null item và trả HTTP 400; E2E xác nhận |
| BUG-31 | Hai request /start đồng thời publish 4 message cho 2 Delivery | StartedAt làm marker chống start trùng; request cạnh tranh nhận HTTP 409; E2E đo queue còn đúng 2 message | Fixed and E2E verified |
| BUG-32 | Hai request /retry-failed đồng thời publish 2 message cho một Delivery | Retry batch marker dùng Processing + CompletedAt; request cạnh tranh nhận HTTP 409; E2E đo queue còn đúng 1 message | Fixed and E2E verified |

## 4. Lỗi mới xác nhận, chưa sửa

| Mã | Lỗi | Bằng chứng | Mức độ |
|---|---|---|---|
| BUG-30 | API bỏ qua header Idempotency-Key khi tạo campaign | Hai POST cùng payload và cùng key đều HTTP 201 nhưng trả hai campaign ID khác nhau | HIGH |
| SEC-01 | GET /recipients không yêu cầu xác thực và trả email/số điện thoại người nhận | E2E gọi không token/API key, nhận HTTP 200 và dữ liệu seeded PII | HIGH |

**Lý do chưa tự ý sửa SEC-01:** cần chọn mô hình xác thực và cách cấp key/token cho Admin Client, demo local và môi trường triển khai. Thêm một key mặc định cố định vào mã nguồn sẽ tạo cảm giác an toàn giả.

**BUG-30** cần lưu trữ idempotency key bền vững ở DB, unique constraint và quy tắc xử lý khi cùng key nhưng payload khác nhau. Không dùng cache trong bộ nhớ vì không sống qua restart hoặc nhiều API instance.

## 5. Rủi ro kiến trúc còn mở

1. **Transactional Outbox chưa có:** Pending có thể resume sau sự cố, nhưng DB commit và RabbitMQ publish vẫn là hai thao tác riêng.
2. **Exactly-once với nhà cung cấp ngoài chưa đảm bảo:** nếu provider nhận message rồi process chết trước khi DB lưu Sent, vẫn có thể gửi trùng. Cần provider-side idempotency key hoặc cơ chế reconciliation.
3. **Unique email ở DB chưa có:** hiện API path được tuần tự hóa, nhưng DB unique index theo email đã chuẩn hóa và migration vẫn cần thiết để bảo vệ mọi writer.
4. **EF Core migrations chưa có:** startup dùng EnsureCreated; database đã tồn tại không tự được nâng schema bởi EnsureCreated.
5. **DLQ không có retry/backoff tự động:** lỗi tạm thời trong Worker có thể bị chuyển DLQ ngay, cần bounded retry, backoff và quy trình redrive.
6. **Chưa giới hạn số người nhận/request body:** batch 50 đã chạy đạt, nhưng chưa kiểm thử ngưỡng cực lớn và chưa có quota/pagination.
7. **Chưa kiểm thử nhà cung cấp thật:** Email/SMS hiện được mô phỏng. Không xem demo Sender là bằng chứng tích hợp SMTP/SMS gateway thật.
8. **Chưa thực hiện kill -9 đúng thời điểm sau provider success trước DB commit:** rủi ro crash window vẫn còn.

## 6. Các điểm đã vượt qua

- Chuỗi SQL injection-shaped được lưu như dữ liệu; bảng Recipients vẫn truy vấn bình thường.
- E2E không tái hiện HTTP 500 trong các trường hợp dữ liệu biên đã được đưa vào test.
- Gọi /start đồng thời không làm AttemptCount tăng hai lần.
- Retry đồng thời không làm một Delivery bị thử thêm nhiều hơn một lần.
- Queue giữ được job khi hai Worker dừng.
- Pending được resume sau khi RabbitMQ khởi động lại.
- API phục hồi sau PostgreSQL restart và sau khi tự restart.
- GSS/Kerberos client probing không còn xuất hiện trong log sau khi cấu hình GSS Encryption Mode=Disable trong môi trường demo.

## 7. Quy tắc báo cáo

- "Đã xác nhận" chỉ dùng cho kết quả có log hoặc test tái hiện.
- "Nghi vấn" dùng cho vấn đề nhìn thấy trong code nhưng chưa có test tái hiện.
- "Hạn chế kiến trúc" không tự động được tính là bug runtime.
- Không coi workflow build xanh là bằng chứng cho hành vi runtime.
- Không merge nhánh này vào main khi chưa có yêu cầu rõ ràng.

