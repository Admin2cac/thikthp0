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
docker compose up --build -d
```

Các dịch vụ sau khi khởi chạy:
- **Campaign API**: `http://localhost:5080` (health check: `http://localhost:5080/health`)
- **RabbitMQ Management UI**: `http://localhost:15672` (`guest` / `guest`)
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

## 4. Danh sách API chính

| Method | Endpoint | Mô tả |
|---|---|---|
| `GET` | `/health` | Kiểm tra trạng thái API & kết nối Database |
| `GET` | `/recipients` | Lấy danh sách người nhận mẫu (seed sẵn 8 người) |
| `POST` | `/recipients` | Thêm người nhận mới |
| `POST` | `/campaigns` | Tạo chiến dịch mới (`Recipients`, `RecipientIds` hoặc `UseAllActiveRecipients: true`) |
| `GET` | `/campaigns` | Danh sách chiến dịch kèm số lượng `Pending`, `Sent`, `Failed` |
| `GET` | `/campaigns/{id}` | Chi tiết một chiến dịch |
| `POST` | `/campaigns/{id}/start` | Sinh job và đẩy vào RabbitMQ |
| `GET` | `/campaigns/{id}/deliveries?status=Failed` | Chi tiết kết quả gửi (lọc tùy chọn theo trạng thái) |
| `POST` | `/campaigns/{id}/retry-failed` | Đẩy lại toàn bộ job `Failed` của chiến dịch vào RabbitMQ |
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
- **Idempotent Consumer**: Kiểm tra trạng thái `Sent` trước khi gửi để tránh gửi trùng.
- **Persistent Queue & Messages**: Durable queue + persistent delivery mode tránh mất job khi broker/worker restart.
- **Dead-Letter Queue (DLQ)**: Queue `notification.jobs` gắn `notification.dlx` → `notification.dlq` cho message lỗi định dạng.
- **Correlation ID**: Gắn xuyên suốt từ lúc tạo delivery → RabbitMQ message → log của Worker.
- **Deterministic Failure để demo retry**: Địa chỉ chứa `fail` hoặc `invalid` sẽ luôn báo lỗi.
