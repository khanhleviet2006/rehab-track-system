# Nạp firmware ESP32_Angle_Sensor

1. Dùng Arduino IDE và board package **esp32 by Espressif Systems 2.0.17**. Chọn board ESP32 gốc phù hợp. Bản build dùng **ESP32 Dev Module**, partition mặc định. ESP32-C3 không hỗ trợ Classic SPP.
2. Mở ESP32_Angle_Sensor.ino. Đối chiếu SdaPin, SclPin với board và mạch thật. Giá trị mặc định lấy từ Arduino board variant. Giữ 100 kHz khi dây và pull-up chưa chứng minh ổn định. Có thể đổi I2cHz thành 400000 sau khi đo. Firmware dò 0x68/0x69 và kiểm WHO_AM_I của MPU6050/6500. Nếu gắn cả hai, đặt I2cAddress cụ thể.
3. Chọn trục theo cách gá. UseGyroX=true dùng roll quanh X với gia tốc Y/Z. false dùng pitch quanh Y với gia tốc X/Z. AngleSign chọn +1 hoặc −1. Một IMU đo góc nghiêng. Cần giữ cố định đoạn chi tham chiếu và đối chiếu với thước góc để diễn giải thành ROM khuỷu.
4. Nạp qua USB và mở Serial Monitor 115200. Giữ IMU yên cho tới thông báo hoàn tất 300 mẫu bias gyro, dự kiến khoảng 3 giây. Lệnh USB **c** cân chỉnh lại, **z** lấy góc hiện tại làm gốc. Dừng phiên tập trước khi cân chỉnh hoặc đổi gốc. Góc gốc và bias giữ trong RAM của ESP32.
5. Ghép đôi tên **ESP32_Angle_Sensor**, chọn COM **Outgoing** SPP trên Windows. Khung mỗi dòng là ANGLE,bootId,seq,ms,angle. Kiểm tra ở 1 m trước. Serial Monitor USB dùng cho log và hiệu chuẩn.

Lịch mục tiêu 10 ms cho MPU, 20 ms cho phát. Complementary filter dùng delta thực và tần số sửa gia tốc 0,8 Hz. Khi gia tốc khác xa trọng lực, firmware tạm bỏ bước sửa từ accelerometer. I²C lỗi không phát lại góc cũ. Mailbox một mẫu và task TX tách khỏi đọc IMU. esp_spp_write chỉ có tối đa một write đang chờ. Khi congested hoặc mất kết nối, bỏ slot và sequence báo khoảng thiếu cho PC.

Wi-Fi để tắt sau reset bằng cách không khởi tạo. Mặc định giữ mức công suất Classic của core. Nếu board và quy định ở nơi sử dụng cho phép, bật ConfigureClassicPower để thử giới hạn esp_bredr_tx_power_set 0 đến +3 dBm. Đọc kết quả API qua USB và đo lại thiết bị. Thay đổi này không bảo đảm phạm vi.
