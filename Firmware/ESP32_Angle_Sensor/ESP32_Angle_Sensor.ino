#include <Arduino.h>
#include <BluetoothSerial.h>
#include <Wire.h>
#include <esp_bt.h>
#include <esp_spp_api.h>
#include <esp_system.h>
#include <math.h>

#if !defined(CONFIG_IDF_TARGET_ESP32) || !defined(CONFIG_BT_SPP_ENABLED)
#error Select an original ESP32 board with Bluetooth Classic SPP.
#endif

// Review the board variant and existing wiring before upload. SDA/SCL are
// the Arduino board defaults, not assumptions about a particular PCB.
constexpr int SdaPin = SDA;
constexpr int SclPin = SCL;
constexpr uint32_t I2cHz = 100000; // Use 400000 only after wiring verification.
constexpr uint8_t I2cAddress = 0;  // Auto-detect 0x68/0x69, reject ambiguity.
constexpr bool UseGyroX = true;  // X roll, or Y pitch when false.
constexpr int AngleSign = 1;
constexpr float FilterHz = 0.8f;  // Accelerometer correction crossover, Hz.
constexpr bool ConfigureClassicPower = false;
constexpr uint32_t SampleUs = 10000;
constexpr uint32_t SendUs = 20000;
constexpr unsigned BiasSamples = 300;

BluetoothSerial bluetooth;
QueueHandle_t mailbox;
portMUX_TYPE sppLock = portMUX_INITIALIZER_UNLOCKED;
uint32_t sppHandle = 0;
bool sppCongested = false, sppWriting = false;
uint32_t bootId, sequence = 0;
uint8_t imu = 0;
bool streaming = false;
float angle = 0, zeroOffset = 0, biasSum = 0, gyroBias = 0;
unsigned stationarySamples = 0;
uint32_t nextSample, nextSend, lastValidUs = 0, nextProbe = 0, nextErrorLog = 0;
bool initialized = false;
uint32_t pendingSampleUs;
bool pendingSample = false;

struct Sample {
  uint32_t sequence, ms;
  float angle;
};

bool due(uint32_t now, uint32_t deadline) {
  return int32_t(now - deadline) >= 0;
}

bool writeReg(uint8_t reg, uint8_t value) {
  Wire.beginTransmission(imu);
  Wire.write(reg);
  Wire.write(value);
  return Wire.endTransmission() == 0;
}

bool readRegs(uint8_t device, uint8_t reg, uint8_t* values, uint8_t size) {
  Wire.beginTransmission(device);
  Wire.write(reg);
  if (Wire.endTransmission(false) != 0) return false;
  if (Wire.requestFrom(device, size) != size) return false;
  for (uint8_t i = 0; i < size; i++) values[i] = Wire.read();
  return true;
}

bool supportedImu(uint8_t address) {
  uint8_t who;
  return readRegs(address, 0x75, &who, 1) && (who == 0x68 || who == 0x70);
}

bool configureImu() {
  if (I2cAddress != 0) {
    if (!supportedImu(I2cAddress)) return false;
    imu = I2cAddress;
  } else {
    bool low = supportedImu(0x68), high = supportedImu(0x69);
    if (low == high) return false;
    imu = low ? 0x68 : 0x69;
  }
  // PLL clock, ±2 g, ±250 deg/s. DLPF mode 3 (~42–44 Hz on MPU6050);
  // 1 kHz / (1 + 9) = 100 Hz internal sample rate.
  return writeReg(0x6B, 1) && writeReg(0x6C, 0) &&
         writeReg(0x1A, 3) && writeReg(0x19, 9) &&
         writeReg(0x1B, 0) && writeReg(0x1C, 0);
}

int16_t wordAt(const uint8_t* data) {
  return int16_t((uint16_t(data[0]) << 8) | uint16_t(data[1]));
}

float wrapAngle(float value) {
  return remainderf(value, 360.0f);
}

void logImuError(uint32_t now) {
  if (due(now, nextErrorLog)) {
    Serial.println("MPU read/config error; no sample sent.");
    nextErrorLog = now + 2000000;
  }
}

bool sampleImu(uint32_t& sampleUs) {
  // DATA_RDY avoids representing a previously read register value as a new sample.
  uint8_t status;
  if (!readRegs(imu, 0x3A, &status, 1)) {
    imu = 0;
    initialized = false;
    return false;
  }
  if (!(status & 1)) return false;
  uint8_t data[14];
  if (!readRegs(imu, 0x3B, data, sizeof(data))) {
    imu = 0;
    initialized = false;
    return false;
  }
  sampleUs = micros();
  float ax = wordAt(data) / 16384.0f;
  float ay = wordAt(data + 2) / 16384.0f;
  float az = wordAt(data + 4) / 16384.0f;
  float gx = wordAt(data + 8) / 131.0f;
  float gy = wordAt(data + 10) / 131.0f;
  float gz = wordAt(data + 12) / 131.0f;
  float magnitude = sqrtf(ax * ax + ay * ay + az * az);
  float transverse = UseGyroX ? ay : -ax;
  float gravityPlane = sqrtf(transverse * transverse + az * az);
  bool trustAccel = fabsf(magnitude - 1.0f) < 0.15f && gravityPlane > 0.2f;
  float accelAngle = atan2f(transverse, az) * RAD_TO_DEG;
  float gyro = UseGyroX ? gx : gy;

  if (!streaming) {
    bool stationary = trustAccel && fabsf(gx) < 3 && fabsf(gy) < 3 && fabsf(gz) < 3;
    if (!stationary) {
      biasSum = 0;
      stationarySamples = 0;
      return false;
    }
    biasSum += gyro;
    if (++stationarySamples < BiasSamples) return false;
    gyroBias = biasSum / BiasSamples;
    streaming = true;
    Serial.println("Gyro calibration complete.");
  }

  float dt = uint32_t(sampleUs - lastValidUs) * 1e-6f;
  if (!initialized || dt > 0.1f) {
    initialized = false;
    if (!trustAccel) return false;
    angle = accelAngle;
    initialized = true;
  } else {
    float predicted = angle + (gyro - gyroBias) * dt;
    float correction = trustAccel ? 1.0f - expf(-2.0f * PI * FilterHz * dt) : 0.0f;
    angle = wrapAngle(predicted + correction * wrapAngle(accelAngle - predicted));
  }
  lastValidUs = sampleUs;
  return isfinite(angle);
}

void onSpp(esp_spp_cb_event_t event, esp_spp_cb_param_t* param) {
  portENTER_CRITICAL(&sppLock);
  if (event == ESP_SPP_SRV_OPEN_EVT && !sppHandle) {
    sppHandle = param->srv_open.handle;
    sppCongested = sppWriting = false;
  } else if (event == ESP_SPP_CLOSE_EVT && param->close.handle == sppHandle) {
    sppHandle = 0;
    sppCongested = sppWriting = false;
  } else if (event == ESP_SPP_WRITE_EVT && param->write.handle == sppHandle) {
    sppWriting = false;
    sppCongested = param->write.cong;
  } else if (event == ESP_SPP_CONG_EVT && param->cong.handle == sppHandle) {
    sppCongested = param->cong.cong;
  }
  portEXIT_CRITICAL(&sppLock);
}

void transmit(void*) {
  Sample sample;
  // ESP-IDF copies the bytes into the Bluetooth task. Keep at most one
  // write outstanding and discard mailbox samples during congestion.
  char frame[80];
  while (true) {
    if (xQueueReceive(mailbox, &sample, portMAX_DELAY) != pdTRUE) continue;
    uint32_t handle = 0;
    portENTER_CRITICAL(&sppLock);
    if (sppHandle && !sppCongested && !sppWriting) {
      handle = sppHandle;
      sppWriting = true;
    }
    portEXIT_CRITICAL(&sppLock);
    if (!handle) continue;
    int count = snprintf(frame, sizeof(frame), "ANGLE,%lu,%lu,%lu,%.2f\n",
                         (unsigned long)bootId, (unsigned long)sample.sequence,
                         (unsigned long)sample.ms, sample.angle);
    esp_err_t result = esp_spp_write(handle, count, reinterpret_cast<uint8_t*>(frame));
    if (result != ESP_OK) {
      portENTER_CRITICAL(&sppLock);
      if (sppHandle == handle) sppWriting = false;
      portEXIT_CRITICAL(&sppLock);
      Serial.printf("esp_spp_write: %s\n", esp_err_to_name(result));
    }
  }
}

void setup() {
  Serial.begin(115200);
  // Wi-Fi starts off after reset on this core. Do not initialize Wi-Fi or
  // include WiFi.h; Classic SPP is the only configured radio service.
  Wire.begin(SdaPin, SclPin, I2cHz);
  Wire.setTimeOut(4);
  bootId = esp_random();
  if (!bootId) bootId = 1;
  mailbox = xQueueCreate(1, sizeof(Sample));
  bluetooth.register_callback(onSpp);
  if (!mailbox || !bluetooth.begin("ESP32_Angle_Sensor") ||
      xTaskCreate(transmit, "SPP-TX", 4096, nullptr, 1, nullptr) != pdPASS) {
    Serial.println("Unable to initialize Classic SPP.");
    if (mailbox) { vQueueDelete(mailbox); mailbox = nullptr; }
    return;
  }
  if (ConfigureClassicPower) {
    // Optional board-validated cap. ESP_PWR_LVL_P3 is +3 dBm, no boost by default.
    esp_err_t result = esp_bredr_tx_power_set(ESP_PWR_LVL_N0, ESP_PWR_LVL_P3);
    Serial.printf("Classic power configuration: %s\n", esp_err_to_name(result));
  }
  nextSample = nextSend = nextProbe = nextErrorLog = micros();
  Serial.println("Keep the IMU stationary for gyro calibration. USB commands: c, z.");
}

void loop() {
  if (!mailbox) { vTaskDelay(pdMS_TO_TICKS(20)); return; }
  if (Serial.available()) {
    int command = Serial.read();
    if (command == 'c') {
      streaming = initialized = pendingSample = false;
      stationarySamples = 0;
      biasSum = 0;
    } else if (command == 'z' && initialized) {
      zeroOffset = angle;
      pendingSample = false;
      // A change of reference is an acquisition boundary for the receiver.
      sequence++;
    }
  }

  uint32_t now = micros();
  if (!imu && due(now, nextProbe)) {
    nextProbe = now + 1000000;
    if (!configureImu()) {
      imu = 0;
      logImuError(now);
    }
  }
  if (due(now, nextSample)) {
    nextSample += (uint32_t(now - nextSample) / SampleUs + 1) * SampleUs;
    uint32_t sampledAtUs;
    bool valid = imu && sampleImu(sampledAtUs);
    if (valid) {
      pendingSampleUs = sampledAtUs;
      pendingSample = true;
    }
    if (!imu) {
      pendingSample = false;
      logImuError(now);
    }
    if (due(now, nextSend)) {
      uint32_t slots = uint32_t(now - nextSend) / SendUs + 1;
      nextSend += slots * SendUs;
      sequence += slots;
      if (pendingSample && uint32_t(micros() - pendingSampleUs) < 15000) {
        uint32_t sampledAtMs = millis() - uint32_t(micros() - pendingSampleUs) / 1000;
        Sample sample = { sequence, sampledAtMs, AngleSign * wrapAngle(angle - zeroOffset) };
        xQueueOverwrite(mailbox, &sample);
      }
      pendingSample = false;
    }
  }
  // Leave CPU time for the idle task while preserving the micros() schedule.
  if (int32_t(nextSample - micros()) > 2000) vTaskDelay(1);
  else taskYIELD();
}
