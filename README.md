# Đề tài 11 — Hệ thống gửi thông báo hàng loạt (BulkNotificationSystem)

Hệ thống phân tán xây dựng bằng **.NET 10**, **ASP.NET Core Minimal API**, **PostgreSQL 16**, **RabbitMQ** và **Docker Compose**.

## 1. Kiến trúc hệ thống

```text
Admin Client -> Campaign API -> RabbitMQ (notification.jobs + DLQ) -> Notification Workers (worker-1, worker-2)
                     |                                                           |
                     +-----------------------> PostgreSQL <----------------------+
```

## 2. Cấu trúc solution

- `src/BulkNotification.Shared`: Entity (`Recipient`, `Campaign`, `Delivery`), `NotificationDbContext`, contract message RabbitMQ và tên queue/DLQ.
- `src/Campaign.Api`: REST API (Minimal API) tiếp nhận chiến dịch, sinh delivery job, đẩy vào RabbitMQ, theo dõi `Pending`/`Sent`/`Failed` và chạy lại job lỗi.
- `src/Notification.Worker`: Worker Service lắng nghe `notification.jobs`, xử lý độc lập nhiều instance (`worker-1`, `worker-2`), mô phỏng gửi Email/SMS, idempotent consumer, manual ACK và cập nhật kết quả vào PostgreSQL.
- `src/Admin.Client`: Ứng dụng Console tương tác gọi REST API để demo toàn bộ luồng.

## 3. Chạy toàn bộ hệ thống bằng Docker Compose

```bash
cp .env.example .env   # Git Bash: tao file cau hinh local
# Doi cac mat khau mau trong .env truoc khi trien khai that
docker compose up --build -d
```

Các dịch vụ sau khi khởi chạy:
- **Campaign API**: `http://localhost:5080` (health check: `http://localhost:5080/health`)
- **RabbitMQ Management UI**: `http://localhost:15672` (`notifyapp` / `notifyapp-dev-only-change-me` khi sử dụng cấu hình mặc định của Compose hoặc file .env được sao chép từ .env.example)
- **PostgreSQL**: `localhost:5432` (`notifier` / `notifier123`, DB: `notificationdb`)
- **2 Workers**: `notify-worker-1` và `notify-worker-2`

Xem log phân chia công việc giữa 2 worker:

```bash
docker compose logs -f notification-worker-1 notification-worker-2
```

Chạy Admin Client (trên máy host):

```bash
dotnet run --project src/Admin.Client
```

Hoặc chạy Admin Client trong Docker:

```bash
docker compose --profile client run --rm admin-client
```


## 3.1. Cấu hình môi trường và tài khoản RabbitMQ

- Sao chép .env.example thành .env và thay các mật khẩu mẫu trước khi triển khai thật.
- Compose dùng tài khoản ứng dụng RabbitMQ riêng (notifyapp), không dùng guest từ các container. RabbitMQ mặc định chỉ cho guest kết nối từ localhost. Cùng bộ thông tin mặc định được cấu hình trong appsettings.json để chạy API/Worker trực tiếp trên máy host.
- Nếu đang dùng volume rabbitmqdata cũ được khởi tạo trước khi đổi tài khoản, biến RABBITMQ_DEFAULT_USER/PASS không tự tạo lại user trên volume đã tồn tại. Chạy một lần:

```bash
docker compose exec rabbitmq rabbitmqctl add_user notifyapp notifyapp-dev-only-change-me
docker compose exec rabbitmq rabbitmqctl set_permissions -p / notifyapp ".*" ".*" ".*"
```

Nếu user đã tồn tại, dùng rabbitmqctl change_password notifyapp "<mat-khau-trong-.env>" rồi chạy lại lệnh set_permissions. Nếu đổi tên user trong .env, thay notifyapp trong các lệnh tương ứng.

## 4. Danh sách API chính

| Method | Endpoint | Mô tả |
|---|---|---|
| `GET` | `/health` | Kiểm tra đồng thời PostgreSQL và RabbitMQ |
| `GET` | `/recipients` | Lấy danh sách người nhận mẫu (seed sẵn 8 người) |
| `POST` | `/recipients` | Thêm người nhận mới |
| `POST` | `/campaigns` | Tạo chiến dịch mới (`Recipients`, `RecipientIds` hoặc `UseAllActiveRecipients: true`) |
| `GET` | `/campaigns` | Danh sách chiến dịch kèm số lượng `Pending`, `Sent`, `Failed` |
| `GET` | `/campaigns/{id}` | Chi tiết một chiến dịch |
| `POST` | `/campaigns/{id}/start` | Đẩy các job Pending; có thể gọi lại để tiếp tục sau lỗi broker |
| `GET` | `/campaigns/{id}/deliveries?status=Failed` | Chi tiết kết quả gửi (lọc tùy chọn theo trạng thái) |
| `POST` | `/campaigns/{id}/retry-failed` | Phát lại job `Failed` và `Pending` còn trong giới hạn 3 lần thử |
| `POST` | `/deliveries/{deliveryId}/retry` | Chạy lại một job `Failed` cụ thể |

## 5. Ví dụ test nhanh bằng curl

```bash
# 1. Tạo chiến dịch dùng toàn bộ 8 người nhận mẫu
curl -X POST http://localhost:5080/campaigns \
  -H "Content-Type: application/json" \
  -d '{"title":"Thong bao bao tri","message":"He thong bao tri luc 23:00","channel":"Email","useAllActiveRecipients":true}'

# 2. Bắt đầu gửi (thay <ID> bằng id vừa nhận)
curl -X POST http://localhost:5080/campaigns/<ID>/start

# 3. Xem tiến độ Pending / Sent / Failed
curl http://localhost:5080/campaigns/<ID>

# 4. Xem chi tiết từng job (kèm worker xử lý và lỗi nếu có)
curl http://localhost:5080/campaigns/<ID>/deliveries

# 5. Chạy lại các job bị Failed
curl -X POST http://localhost:5080/campaigns/<ID>/retry-failed
```

## 6. Điểm kỹ thuật nổi bật & mở rộng

- **Cân bằng tải nhiều Worker**: `BasicQos(prefetchCount: 1)` + `autoAck: false`.
- **Idempotent Consumer**: Dùng PostgreSQL transaction-scoped advisory lock theo Delivery và đối chiếu AttemptNumber để chặn job trùng giữa nhiều Worker.
- **Publisher confirms**: Bật publisher confirmation tracking và `mandatory: true`; API chỉ coi publish thành công sau khi broker xác nhận và message được định tuyến.
- **Persistent Queue & Messages**: Durable queue + persistent delivery mode tránh mất job khi broker/worker restart.
- **Dead-Letter Queue (DLQ)**: Message JSON hỏng và lỗi xử lý ngoài dự kiến được NACK với `requeue: false` để chuyển vào `notification.dlq`, tránh vòng lặp requeue vô hạn.
- **Correlation ID**: Gắn xuyên suốt từ lúc tạo delivery → RabbitMQ message → log của Worker.
- **Deterministic Failure để demo retry**: Địa chỉ chứa `fail` hoặc `invalid` sẽ luôn báo lỗi.
