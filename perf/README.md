# Bộ kiểm thử hiệu năng (Performance & Concurrency Tests)

Bộ test được thiết kế riêng cho cấu hình VPS **2 vCPU / 4 GB RAM / 40 GB SSD**, chạy bằng container **`grafana/k6`** từ máy Windows (không cài k6 lên VPS, không chạm vào database production).

## Danh sách 4 kịch bản

| Kịch bản | File script | Mục tiêu | Ngưỡng đạt mặc định |
| :--- | :--- | :--- | :--- |
| `idempotency` | `k6/04-idempotency-storm.js` | 20 request đồng thời cùng 1 `Idempotency-Key` | 0 lỗi `5xx`, chỉ trừ đúng 1 vé trong kho |
| `flash-sale` | `k6/01-flash-sale-spike.js` | 200 người tranh 100 vé đồng loạt | Đúng 100 `201`, 100 `409`, 0 `5xx`, **0 oversell** |
| `load` | `k6/02-full-checkout-load.js` | Tải ổn định 20 → 40 → 50 VU đi hết luồng mua vé | `checkout_success_rate > 99%`, `0` lỗi `5xx` |
| `stress` | `k6/03-stress-breakpoint.js` | Tăng dần 20 → 160 VU tìm điểm nghẽn (tự ngắt nếu `5xx ≥ 5%` hoặc `p95 ≥ 3s`) | 0 oversell kể cả khi chịu tải cực đại |

---

## Cách 1: Chạy trực tiếp trên VPS (cô lập 100%, khôi phục sạch sau 5 giây)

Stack production của bạn đang chạy tại `/opt/ticketing/docker-compose.yml` với image đã pull sẵn trên VPS.

### Bước 1 — Copy file compose tạm lên VPS (từ máy Windows)
```powershell
scp d:\QuanLySuKienBanVe\perf\docker-compose.vps-perf.yml root@<IP_VPS>:/root/docker-compose.vps-perf.yml
```

### Bước 2 — Dừng tạm production & bật stack perf cô lập (trên VPS)
```bash
# 1. Dừng tạm prod để nhường trọn 2 vCPU / 4 GB RAM (KHÔNG xóa dữ liệu pgdata)
cd /opt/ticketing
docker compose stop

# 2. Bật stack test cô lập trên port nội bộ 127.0.0.1:8081
docker compose -p ticketing-perf -f /root/docker-compose.vps-perf.yml up -d

# 3. Chờ API khỏe (Healthy)
for i in $(seq 1 20); do curl -sf http://127.0.0.1:8081/health && break; sleep 2; done
```

*(Tùy chọn: mở thêm 1 cửa sổ SSH thứ hai trên VPS để theo dõi RAM/CPU trong lúc test)*:
```bash
watch -n 2 "docker stats --no-stream --format 'table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}'"
```

### Bước 3 — Mở SSH tunnel & chạy `grafana/k6` (trên máy Windows)

- **Cửa sổ PowerShell #1** (giữ nguyên mở suốt lúc test; nếu `grafana/k6` báo `connection refused`, đổi `-L 18081:...` thành `-L 0.0.0.0:18081:...`):
  ```powershell
  ssh -N -L 18081:127.0.0.1:8081 root@<IP_VPS>
  ```

- **Cửa sổ PowerShell #2** (chạy từng kịch bản hoặc tất cả):
  ```powershell
  cd d:\QuanLySuKienBanVe
  .\perf\run-perf.ps1 -Scenario flash-sale
  .\perf\run-perf.ps1 -Scenario idempotency
  .\perf\run-perf.ps1 -Scenario load
  .\perf\run-perf.ps1 -Scenario stress
  # Hoặc chạy 1 lượt cả 4 bài:
  # .\perf\run-perf.ps1 -Scenario all
  ```

Sau khi chạy xong, bấm **`Ctrl + C`** ở Cửa sổ #1 để đóng SSH tunnel.

### Bước 4 — Xóa sạch stack test & bật lại production (trên VPS)
```bash
# 1. Xóa sạch container, network, log và volume DB tạm của đợt test
docker compose -p ticketing-perf -f /root/docker-compose.vps-perf.yml down -v

# 2. Bật lại stack production nguyên trạng
cd /opt/ticketing
docker compose start
```

### Checklist xác nhận VPS đã quay về trạng thái sạch
```bash
docker ps                                  # Các container ticketing-* ở trạng thái Up / healthy
docker volume ls                           # Không còn volume ticketing-perf_*
df -h / && free -h                         # Kiểm tra dung lượng ổ 40 GB và RAM trống
curl -sf http://127.0.0.1:8080/health      # Trả về Healthy
```

---

## Cách 2: Chạy giả lập trên máy Windows (2 vCPU / 4 GB RAM)

Không cần đụng VPS — compose local giới hạn sẵn `cpus: 2.0` (`1.0` API + `0.8` Postgres + `0.2` Redis) và `640M / 768M / 128M` RAM:

```powershell
cd d:\QuanLySuKienBanVe

# 1. Build & khởi động stack giả lập tại 127.0.0.1:8081
docker compose -p ticketing-perf-local -f perf/docker-compose.perf.yml up -d --build

# 2. Chạy test (dùng grafana/k6 hoặc thêm -UseLocalK6 nếu đã cài k6.exe)
.\perf\run-perf.ps1 -Scenario all

# 3. Xóa sạch sau khi test xong
docker compose -p ticketing-perf-local -f perf/docker-compose.perf.yml down -v
```

---

## Đọc kết quả báo cáo

Mỗi lần chạy đều tự lưu file JSON chi tiết tại `perf/results/<scenario>-<timestamp>.json` với các chỉ số chính:
- `metrics.http_req_duration.values`: độ trễ `med` (p50), `p(95)`, `max` (ms).
- `metrics.http_reqs.values.rate`: tốc độ xử lý trung bình (req/s).
- `metrics.reserve_created_201` / `metrics.reserve_sold_out_409`: số lượng mua thành công vs hết vé trong Flash Sale.
- `root_group.checks` và log `[INVENTORY CHECK ...]`: xác nhận **0 oversell** trực tiếp từ dữ liệu `TicketTypes` sau khi kết thúc tải.
