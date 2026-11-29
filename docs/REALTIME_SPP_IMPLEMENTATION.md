# Bluetooth SPP và xử lý real-time trong RehabTrack

Bản sửa dựa trên master 6c58d72 của khanhleviet2006/rehab-track-system. Checkout này dùng WPF .NET Framework 4.8, SQL Server RehabDB và System.Data.SqlClient. Mô tả yêu cầu ghi PostgreSQL, nhưng mã nguồn đích dùng SQL Server. Không đổi backend/schema và không kết nối PostgreSQL. Repository chưa có firmware ESP32; hàm RDP trong DataOptimizer không nằm trên đường thu dữ liệu. LiveCharts 0.9.7 phục vụ biểu đồ cũ. LiveChartsCore 2.x đã có trong package references.

## Kết quả audit và lựa chọn triển khai

| Phát hiện | Trước | Sau |
|---|---|---|
| Dò cổng chậm, mở sai thiết bị | Thử lần lượt mọi COM, ReadLine timeout 1 giây, chấp nhận cổng bất kỳ gửi một số và mở lại sau khi dò | Ưu tiên COM đi được chỉ định hoặc COM đã xác nhận. Dò PnP Bluetooth SPP một lượt khi cần, ưu tiên tên ESP32 nếu Windows cung cấp, xác nhận khung ANGLE và dùng tiếp handle đang mở |
| Cổng mở nhưng góc đứng | DataReceived gọi ReadLine, catch rỗng, trạng thái chỉ dựa trên Open | Mỗi phiên có một worker sở hữu Open/Read/Dispose. Đọc dữ liệu đang có, read timeout dự phòng 100 ms, parser LF/CRLF giữ khung tách nhỏ. Connected khi có mẫu hợp lệ |
| Trễ, mất điểm đỉnh | Trung bình 2 mẫu, bỏ 2/3 mẫu ghi JSON, ConcurrentQueue không giới hạn, UI kiêm đếm reps và lưu | Bỏ lọc và downsample phía PC trên đường thu. Lưu mọi mẫu hợp lệ, thuật toán peak–valley chạy trên worker, UI lấy góc mới nhất và ring 2.048 điểm |
| Biểu đồ giật | Ba series cập nhật cùng nhau, một điểm ngưỡng cho mỗi mẫu và RemoveAt(0) lặp, tick 16 ms | WPF StreamGeometry vẽ đường xanh và vùng tô trong cửa sổ 10 giây. Lớp hiển thị lọc nhẹ giữa các mẫu liền kề, dùng đường Bézier giới hạn trong hai đầu mỗi đoạn và hiển thị góc âm ở 0°, cache lớp trục và ngưỡng theo kích thước/DPI/cấu hình. Tick 33 ms nhắm khoảng 30 lượt/s. Giữ LiveCharts cho histogram, lịch sử và PDF |
| Game nhận góc khi ở lâm sàng | Gửi WebView2 dù không ở tab trò chơi | Khởi tạo khi mở game. Chỉ gửi góc mới nhất khi chơi và còn mẫu tươi. Một tác vụ gửi đang chạy, watchdog JS 750 ms và đặt lại chu kỳ dở khi gián đoạn |
| Reconnect và tính reps qua đoạn mất dữ liệu | Không watchdog, timer cộng thời gian riêng, insert phiên khi mở cổng | Cắt chu kỳ/thời gian hợp lệ ở ranh giới, giữ bộ thu qua reconnect. Insert SQL async khi kết thúc phiên đủ điều kiện, lưu lại cùng nội dung không tạo bản ghi lặp |
| Bluetooth yếu ở 2–3 m | Mã nguồn chưa có bằng chứng đo RF | Chẩn đoán riêng chất lượng nhận, lỗi cảm biến, thời gian xử lý và cập nhật WPF. Mục tiêu phạm vi cần đo thực tế |

## Luồng dữ liệu và tính toàn vẹn

MPU → ESP32 lấy mẫu/lọc 100 Hz mục tiêu → mailbox một mẫu + SPP 50 Hz mục tiêu → COM → worker/parser → kiểm tra sequence/timestamp. Nhánh phân tích lưu mẫu gốc và tính reps/thời gian. Nhánh hiển thị dùng ring 10 giây cho biểu đồ và góc mới nhất cho game. Khi dừng, phiên đủ điều kiện được insert vào TrainingSessions. Lịch sử, báo cáo và Doctor Workspace đọc dữ liệu từ bảng đó.

Khung chuẩn là **ANGLE,bootId,seq,ms,angle** kết thúc LF. Ba số đầu là uint32 thập phân. Góc dùng dấu chấm trong khoảng −180° đến 180°. Boot ID đổi lúc ESP32 reset. Sequence tăng theo lịch phát. Bộ đếm phản ánh thiếu slot do nguồn, nghẽn hoặc truyền nhận. Khung ANGLE,seq,ms,angle cũ dùng dấu hiệu hai bộ đếm quay lùi để nhận reset, có thể nhập nhằng. Khung số đơn legacy chấp nhận trên COM được cấu hình hoặc đã lưu, chỉ có thời điểm nhận và không đo được mất mẫu theo sequence. Bộ dò không xác định được tên thiết bị nếu driver chỉ cung cấp tên COM chung. Khi có nhiều bộ phát hãy chọn COM đi của thiết bị đã ghép đôi.

Parser xử lý khung chia nhỏ, ghép nhiều khung và dòng quá 96 ký tự. Khung lỗi, NaN/Infinity, góc ngoài khoảng, mẫu trùng và đến lùi không vào phân tích. Delta ESP32 được tính theo uint32 để qua mốc tràn và căn mốc bằng Stopwatch của Windows. Không trừ trực tiếp hai đồng hồ để đo latency. Đổi boot ID, thiếu sequence, khung lỗi và khoảng mẫu trên 250 ms tạo ranh giới. Ngưỡng trạng thái mặc định là 0,75 s báo gián đoạn, 4 s thử reconnect. Backoff 0,5–8 s. Thao tác hủy dừng backoff và đợi worker giải phóng tài nguyên. Lệnh mở/đóng của Windows có thể đợi driver trả về, UI vẫn thao tác được trong thời gian chờ.

Giữ góc cuối với nhãn “Dữ liệu cũ” khi mất luồng. Đưa góc âm về 0° và làm mượt chỉ trong màn hình đo trực tiếp. Mẫu thu, reps, ROM và phiên đã lưu giữ giá trị gốc. Không ghi góc giả. Reconnect dùng cùng phiên và tái thiết lập hướng đi của một chu kỳ trước khi đếm. Thời gian hợp lệ không tính các khoảng mất mẫu hoặc lúc game được tạm dừng. JSON giữ Time và Angle, thêm Discontinuity: true tại ranh giới. Biểu đồ lịch sử ngắt đường ở ranh giới, ROM không dùng trace gián đoạn làm đủ bằng chứng. Phiên cũ vẫn đọc được. PeakROM và AvgROM giữ đơn vị và cách tổng hợp, nay dùng toàn bộ mẫu hợp lệ nên có thể khác với lịch sử đã làm mượt/lấy thưa. Khi đạt 1.000.000 mẫu, khoảng 5 giờ 33 phút ở 50 Hz, worker dừng và yêu cầu lưu phần đã thu. Mất điện hoặc buộc tắt tiến trình trước khi lưu sẽ mất phiên đang giữ trong RAM.

## Chạy trên Windows

1. Mở AngleMonitorWPF.csproj hoặc AngleMonitorWPF.slnx bằng Visual Studio với workload .NET desktop development, Developer Pack .NET Framework 4.8 và WebView2 Runtime. Nếu mở .slnx thì dùng Visual Studio 2022 17.13 trở lên. Restore NuGet như dự án gốc.
2. Cấu hình RehabDB trong App.config. Database đang chạy Doctor Workspace không cần migration mới cho thay đổi này. Database mới dùng hướng dẫn schema gốc.
3. Nạp firmware theo [hướng dẫn ESP32](../Firmware/ESP32_Angle_Sensor/README.md). Ghép đôi ESP32_Angle_Sensor và chọn COM **Outgoing** trong Cài đặt nâng cao nếu tự dò không ra. Không mở COM SPP trong Serial Monitor cùng lúc.
4. Dùng hồ sơ thử. Kết nối, chuyển lâm sàng/game, tắt ESP32 giữa lượt tập rồi bật lại, quan sát nhãn dữ liệu cũ và trạng thái nối lại. Kiểm tra thời gian và reps dừng trong khoảng gián đoạn. Sau khi ngắt, kiểm tra chỉ một phiên đã lưu, lịch sử/PDF và Doctor Workspace. Thử đóng hoặc ngắt trong lúc reconnect.
5. Khi chưa kết nối, chọn **Cài đặt nâng cao → Mô phỏng biểu đồ** ở 10/20/50/100 Hz. Mô phỏng đi qua cùng bộ thu/vẽ, không mở COM và không lưu vào hồ sơ. Xuất log và so sánh với trạng thái tắt mô phỏng. OnRender/giây là số lượt vẽ WPF, FPS đầu ra cần profiler Windows. CPU/RAM trong bảng chỉ tính tiến trình WPF, không gồm các tiến trình con WebView2.

## Kiểm thử và benchmark đã chạy

- **15/15** ca C# real-time trên Linux, gồm fake serial, timeout, reconnect, hủy trong reconnect/open, trùng, lỗi, thiếu mẫu, tràn, reset, ngắt reps và đầy ring. **1/1** ca Node kiểm tra bridge game và watchdog. Chưa thực thi COM/driver hoặc WebView2 thật.
- **72/72** trên SQL Server 2022 Developer tạm, gồm 35 nghiệp vụ và 37 integration. Đã kiểm tra dữ liệu cũ, migration gốc chạy hai lần, ghi mẫu gốc, phát lại lệnh lưu đồng thời, đọc dấu gián đoạn, tài khoản bác sĩ và audit. Runner dùng database riêng, container đã dọn.
- Build harness net48 đạt 0 warning/0 error. Restore package, kiểm tra 8 Page XAML và biên dịch tham chiếu C# net48/C# 7.3 đã đạt. Build WPF đầy đủ trên Linux dừng với MSB3644. Biên dịch tham chiếu dùng field XAML sinh tạm và chưa sinh BAML. Workflow Windows đã thêm ca real-time và game.
- Build Arduino Core 2.0.17 cho esp32:esp32:esp32 đạt. Flash 1.105.589 / 1.310.720 byte (84%). Biến tĩnh 40.164 / 327.680 byte (12%). Bản thử kéo thư viện WiFi vượt phân vùng mặc định. Bản cuối giữ Wi-Fi tắt sau reset bằng cách không khởi tạo. Chưa nạp thiết bị.

Phát lại tăng tốc dữ liệu dạng sóng tương đương 60 phút ở từng tốc độ. Chạy parser, tổng hợp reps và sao chép snapshot ring theo thời gian mô phỏng. Không đo render WPF, Bluetooth, COM, WebView2 hoặc SQL trong phép đo này.

| Tần số | Mẫu giữ lại | Snapshot | Điểm ring cuối | Wall ms | CPU ms | RAM đỉnh tiến trình MiB |
|---:|---:|---:|---:|---:|---:|---:|
| 10 Hz | 36.000 | 107.998 | 101 | 216,2 | 210 | 55,6 |
| 20 Hz | 72.000 | 107.999 | 200 | 421,7 | 460 | 64,3 |
| 50 Hz | 180.000 | 108.000 | 501 | 508,3 | 580 | 68,6 |
| 100 Hz | 360.000 | 108.000 | 1.000 | 888,7 | 900 | 81,6 |

RAM đỉnh của tiến trình chung qua các ca nối tiếp. Lệnh chạy lại từ thư mục repository:

    dotnet run -c Release --project tests/Realtime/RehabTrack.Realtime.Tests.csproj
    node --test tests/Realtime/game-bridge.test.js
    dotnet run -c Release --project tests/RehabTrack.Rom.Tests.csproj

Ca SQL dùng thêm -- --integration và biến REHABTRACK_TEST_ADMIN_CONNECTION_STRING trỏ tới master của SQL Server kiểm thử có quyền tạo/xóa database tạm. Kết quả thực thi nằm trong [REALTIME_SPP_TEST_RESULTS.txt](REALTIME_SPP_TEST_RESULTS.txt).

## Nghiệm thu thiết bị và kiểm tra Wi-Fi

Giữ cùng ESP32, nguồn, gá cảm biến, máy Windows và vị trí anten. Dùng hồ sơ thử và cùng mẫu vận động có góc tham chiếu. Chạy mỗi ô ít nhất ba lượt 3–5 phút, sau đó chạy liên tục 60 phút trong điều kiện sử dụng thực tế.

| Khoảng cách | Windows tắt Wi-Fi | Windows Wi-Fi 2,4 GHz | Windows Wi-Fi 5 GHz nếu hỗ trợ |
|---:|---|---|---|
| 1 m | Baseline và đối chiếu góc | Tải mạng cố định | Cùng tải |
| 3 m | Cùng chuyển động | Cùng tải | Cùng tải |
| 5 m | Tầm nhìn thẳng | Cùng tải | Cùng tải |
| 10 m | Tầm nhìn thẳng, thêm một lượt qua vật cản nếu cần | Cùng tải | Cùng tải |

Xuất log mỗi lượt. Ghi Hz, mất mẫu có sequence, khung lỗi, jitter, gián đoạn/nối lại, thời gian xử lý/UI, OnRender, CPU và RAM. Dùng USB log để nhận biết lỗi MPU. Nếu sequence đều nhưng góc dao động khi để yên ở 1 m, kiểm tra IMU, cơ khí, nguồn và hiệu chuẩn. Gap sequence có thể đến từ thiếu mẫu ở firmware, nghẽn SPP hoặc RF. Góc/sequence ổn nhưng OnRender giảm gợi ý giới hạn WPF. Thử với mạng của mình, giữ tải mạng như nhau giữa các lượt. Driver và cấu hình mạng không bị app thay đổi. COM không cung cấp RSSI đáng tin cậy.

Đo latency vật lý từ kích thích đến hiển thị bằng camera tốc độ cao quay cùng mốc chuyển động và màn hình. Lấy nhiều lượt để tính trung vị và P95. Diagnostic “nhận đến cập nhật UI” chỉ dùng đồng hồ Stopwatch trên PC và không gồm latency thiết bị, radio hay scanout. Các mục tiêu 100/50 Hz thiết bị, 30–60 FPS, ≤50 ms trung vị, ≤100 ms P95, mất mẫu <1%, 5–10 m, hoạt động ≥60 phút, PDF/BAML và trải nghiệm thực tế còn cần nghiệm thu. Chưa có kết luận về nhiễu Wi-Fi.

## File bàn giao

- Thêm Communication/BluetoothSppConnection.cs, SerialFrameParser.cs, SimulationInput.cs, Processing/TrainingCapture.cs, RealtimeAnglePlot.cs và TrainingSessionStore.cs.
- Thêm Firmware/ESP32_Angle_Sensor/, tests/Realtime/, tài liệu triển khai và kết quả chạy.
- Sửa AngleMonitorWPF.csproj, MainWindow.xaml/.cs, AnalysisTab.xaml.cs, DatabaseHelper.cs, DeviceSettings.cs, RehabSession.cs, SettingsWindow..xaml/.xaml.cs, Rom/RomModels.cs, Rom/RomMilestoneService.cs, game/game_dynamic.js, tests/Program.cs, tests/RehabTrack.Rom.Tests.csproj và .github/workflows/windows-validation.yml.
