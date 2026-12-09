// SPDX-License-Identifier: LGPL-2.1-or-later
// Tests pins, ADC, random numbers, SPI, I2C and the file system, on the board or in Renode (test/renode/run.py).
//
// Without wires and devices some tests are skipped:
// - SPI needs MOSI (pad 7) connected to MISO (pad 6)
// - I2C needs the register device of the emulator at address 0x42, where register n contains 7 * n + 3
#include <Arduino.h>
#include <InternalFileSystem.h>
#include <SPI.h>
#include <Wire.h>
#include <errno.h>
#include <soc/soc.h>

using namespace Adafruit_LittleFS_Namespace;

static int s_failed;

static void check(const char *name, bool ok, long detail = 0)
{
    if (!ok)
        s_failed++;
    Serial.printf("%s %s (%ld)\r\n", ok ? "PASS" : "FAIL", name, detail);
}

// Runs f in two more tasks and returns the sum of the results
static SemaphoreHandle_t s_done;
static volatile int s_result;
static int (*s_job)(int);

static void jobTask(void *number)
{
    int result = s_job((int)number);
    taskENTER_CRITICAL();
    s_result += result;
    taskEXIT_CRITICAL();
    xSemaphoreGive(s_done);
    vTaskDelete(nullptr);
}

static int inTwoTasks(int (*f)(int))
{
    s_job = f;
    s_result = 0;
    for (int i = 0; i < 2; i++)
        xTaskCreate(jobTask, "job", 1024, (void *)i, 1, nullptr);
    xSemaphoreTake(s_done, portMAX_DELAY);
    xSemaphoreTake(s_done, portMAX_DELAY);
    return s_result;
}

// Pins. The LEDs, because the sketch can drive them itself.

#define A PIN_LED1
#define B PIN_LED2

static volatile int s_calls, s_callsB;
static SemaphoreHandle_t s_edge;

static void count()
{
    s_calls = s_calls + 1;
}

static void countB()
{
    s_callsB = s_callsB + 1;
}

static void countOnce()
{
    count();
    detachInterrupt(A);
}

static void detachB()
{
    count();
    detachInterrupt(B);
}

static void again()
{
    count();
    if (s_calls == 1) { // a new edge during the handler
        digitalWrite(A, LOW);
        digitalWrite(A, HIGH);
    }
}

static void give()
{
    BaseType_t woken = pdFALSE;
    xSemaphoreGiveFromISR(s_edge, &woken);
    portYIELD_FROM_ISR(woken);
}

static int pulses(int n)
{
    s_calls = 0;
    for (int i = 0; i < n; i++) {
        digitalWrite(A, HIGH);
        digitalWrite(A, LOW);
    }
    return s_calls;
}

static void testInterrupts()
{
    pinMode(A, OUTPUT);
    pinMode(B, OUTPUT);
    digitalWrite(A, LOW);
    digitalWrite(B, LOW);

    s_calls = 0;
    check("attach", attachInterrupt(digitalPinToInterrupt(A), count, FALLING) == 1);
    check("no call by attaching FALLING to a low pin", s_calls == 0, s_calls);
    check("FALLING", pulses(3) == 3, s_calls);
    attachInterrupt(A, count, RISING);
    check("no call by changing the edge", s_calls == 3, s_calls);
    check("RISING", pulses(3) == 3, s_calls);
    attachInterrupt(A, count, CHANGE);
    check("CHANGE", pulses(3) == 6, s_calls);
    digitalWrite(A, HIGH);
    bool high = digitalRead(A);
    digitalWrite(A, LOW);
    check("pin is readable with CHANGE", high && !digitalRead(A));

    attachInterrupt(A, count, FALLING);
    digitalWrite(A, HIGH);
    s_calls = 0;
    pinMode(A, OUTPUT);
    digitalWrite(A, LOW);
    int falling = s_calls;
    digitalWrite(A, HIGH);
    check("pinMode keeps the edge", falling == 1 && s_calls == 1, s_calls);
    digitalWrite(A, LOW);

    detachInterrupt(A);
    check("detach", pulses(3) == 0, s_calls);
    digitalWrite(A, HIGH);
    check("pin is readable after detach", digitalRead(A));
    digitalWrite(A, LOW);

    attachInterrupt(A, countOnce, RISING);
    check("detach in the handler", pulses(3) == 1, s_calls);
    attachInterrupt(A, again, RISING);
    s_calls = 0;
    digitalWrite(A, HIGH);
    check("edge during the handler", s_calls == 2, s_calls);
    digitalWrite(A, LOW);

    // Both edges while interrupts are off, so that one handler call sees both pins
    attachInterrupt(A, detachB, RISING);
    attachInterrupt(B, countB, RISING);
    s_calls = s_callsB = 0;
    noInterrupts();
    digitalWrite(B, HIGH);
    digitalWrite(A, HIGH);
    delayMicroseconds(10); // the writes reach the pins later on the chip
    interrupts();
    delayMicroseconds(10); // and the core runs a few more instructions before it takes the interrupt
    check("handler detaches another pin", s_calls == 1 && s_callsB == 0, s_calls * 10 + s_callsB);
    digitalWrite(A, LOW);
    digitalWrite(B, LOW);

    s_edge = xSemaphoreCreateBinary();
    attachInterrupt(A, give, RISING);
    digitalWrite(A, HIGH);
    check("interrupt wakes a task", xSemaphoreTake(s_edge, 10) == pdTRUE);
    digitalWrite(A, LOW);
    detachInterrupt(A);

    // Serial1 takes the pin over in between. Pad 43 is its RX pin.
    attachInterrupt(43, count, FALLING);
    Serial1.begin(9600);
    Serial1.end();
    pinMode(43, OUTPUT);
    digitalWrite(43, LOW);
    attachInterrupt(43, count, FALLING);
    s_calls = 0;
    digitalWrite(43, HIGH);
    int rising = s_calls;
    digitalWrite(43, LOW);
    check("attach again after Serial1", rising == 0 && s_calls == 1, s_calls);
    detachInterrupt(43);
    pinMode(43, INPUT_PULLUP);

    check("level modes are refused", !attachInterrupt(A, count, LOW) && !attachInterrupt(A, count, HIGH));
    check("wrong pins are refused", !attachInterrupt(50, count, RISING) && !attachInterrupt(A, nullptr, RISING));
}

// Input pin 2 is free on the module. In the emulator it gets edges while the chip sleeps.
static void testWakeup()
{
    pinMode(2, INPUT_PULLUP);
    attachInterrupt(2, give, FALLING);
    Serial.println("waiting for an edge on pad 2");
    if (xSemaphoreTake(s_edge, pdMS_TO_TICKS(3000)) == pdTRUE)
        check("pin wakes the chip", true);
    else
        Serial.println("SKIP pin wakes the chip");
    detachInterrupt(2);
}

// Readings of both channels from one task. The pins of the board can be open or move, so a reading is only wrong if it
// is closer to the other channel.
static long s_analogRef[2];

static int analogJob(int n)
{
    int bad = 0;
    for (int i = 0; i < 30; i++) {
        long value = analogRead(n ? PIN_A1 : PIN_A0);
        bad += labs(value - s_analogRef[!n]) < labs(value - s_analogRef[n]);
    }
    return bad;
}

static void testAnalog()
{
    uint32_t start = micros();
    uint32_t value = analogRead(PIN_A0);
    uint32_t us = micros() - start;
    Serial.printf("analog 10 bit %lu", value);
    analogReadResolution(14);
    Serial.printf(", 14 bit %lu", analogRead(PIN_A0));
    analogReadResolution(16);
    Serial.printf(", 16 bit %lu", analogRead(PIN_A0));
    analogReadResolution(14);
    analogReference(AR_INTERNAL_1_5);
    Serial.printf(", 1.5 V %lu, A1 %lu\r\n", analogRead(PIN_A0), analogRead(PIN_A1));
    check("analogRead time in us", us < 1500, us);
    check("pin without ADC", analogRead(PIN_LED1) == 0);
    s_analogRef[0] = analogRead(PIN_A0);
    s_analogRef[1] = analogRead(PIN_A1);
    int bad = inTwoTasks(analogJob);
    check("analogRead in two tasks", bad == 0, bad);
    check("ADC has no power", !(*(volatile uint32_t *)0x40021008 & 1 << 9));
}

static int randomJob(int)
{
    return random();
}

static void testRandom()
{
    randomSeed(42);
    long first = random(), second = random(), third = random();
    randomSeed(42);
    check("same seed, same numbers", random() == first && random() == second && random() == third && first != second);
    randomSeed(42);
    random();
    int sum = inTwoTasks(randomJob);
    check("tasks share the sequence", sum == (int)(second + third));
    randomSeed(0);
    bool inRange = true;
    for (int i = 0; i < 1000; i++) {
        long a = random(10), b = random(-5, 5);
        inRange &= a >= 0 && a < 10 && b >= -5 && b < 5;
    }
    check("ranges", inRange && random(0) == 0 && random(5, 5) == 5 && random(7, 3) == 7);

    static const uint8_t abc[] = {0xba, 0x78, 0x16, 0xbf, 0x8f, 0x01, 0xcf, 0xea, 0x41, 0x41, 0x40, 0xde, 0x5d, 0xae, 0x22, 0x23,
                                  0xb0, 0x03, 0x61, 0xa3, 0x96, 0x17, 0x7a, 0x9c, 0xb4, 0x10, 0xff, 0x61, 0xf2, 0x00, 0x15, 0xad};
    static const uint8_t two[] = {0x24, 0x8d, 0x6a, 0x61, 0xd2, 0x06, 0x38, 0xb8, 0xe5, 0xc0, 0x26, 0x93, 0x0c, 0x3e, 0x60, 0x39,
                                  0xa3, 0x3c, 0xe4, 0x59, 0x64, 0xff, 0x21, 0x67, 0xf6, 0xec, 0xed, 0xd4, 0x19, 0xdb, 0x06, 0xc1};
    uint8_t hash[32];
    sha256("abc", 3, hash);
    bool ok = !memcmp(hash, abc, 32);
    sha256("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", 56, hash);
    check("SHA-256", ok && !memcmp(hash, two, 32));

    uint8_t x[40] = {0}, y[40] = {0}, zero[40] = {0};
    uint32_t start = millis();
    int err = getentropy(x, sizeof(x)) | getentropy(y, sizeof(y));
    check("getentropy", !err && memcmp(x, y, 32) && memcmp(x, x + 8, 32) && memcmp(x + 32, zero, 8), millis() - start);
    uint8_t large[300];
    errno = 0;
    check("getentropy refuses more than 256", getentropy(large, sizeof(large)) == -1 && errno == EINVAL, errno);
    check("arc4random", arc4random() != arc4random());

    // A task with a higher priority interrupts this one at random points
    static volatile uint32_t other;
    static volatile int bad;
    TaskHandle_t task;
    xTaskCreate(
        [](void *) {
            for (int i = 0; i < 1500; i++) {
                vTaskDelay(1);
                other = arc4random();
                bad += other == 0;
            }
            xSemaphoreGive(s_done);
            vTaskDelete(nullptr);
        },
        "random", 1024, nullptr, 2, &task);
    while (xSemaphoreTake(s_done, 0) != pdTRUE) {
        uint32_t mine = arc4random();
        bad += mine == 0 || mine == other;
    }
    check("arc4random in two tasks", bad == 0, bad);
}

static void testPulse()
{
    pinMode(A, OUTPUT);
    digitalWrite(A, LOW);
    xTaskCreate(
        [](void *) {
            vTaskDelay(5);
            digitalWrite(A, HIGH);
            vTaskDelay(10);
            digitalWrite(A, LOW);
            vTaskDelete(nullptr);
        },
        "pulse", 256, nullptr, 2, nullptr);
    long us = pulseIn(A, HIGH);
    check("pulseIn", us > 8500 && us < 10500, us);
    check("pulseIn without a pulse", pulseIn(A, HIGH, 3000) == 0);
    *portOutputRegister(digitalPinToPort(A)) |= digitalPinToBitMask(A);
    bool high = digitalRead(A) && (*portInputRegister(digitalPinToPort(A)) & digitalPinToBitMask(A));
    *portOutputRegister(digitalPinToPort(A)) &= ~digitalPinToBitMask(A);
    check("port registers", high && !digitalRead(A));
}

static bool loopback(const SPISettings &settings, size_t size, size_t txOffset, size_t rxOffset)
{
    static uint8_t tx[128], rx[128];
    for (size_t i = 0; i < sizeof(tx); i++)
        tx[i] = random(256);
    memset(rx, 0x55, sizeof(rx));
    SPI1.beginTransaction(settings);
    SPI1.transfer(tx + txOffset, rx + rxOffset, size);
    SPI1.endTransaction();
    bool ok = !memcmp(tx + txOffset, rx + rxOffset, size);
    for (size_t i = 0; i < sizeof(rx); i++) // nothing outside of the buffer
        if (i < rxOffset || i >= rxOffset + size)
            ok &= rx[i] == 0x55;
    return ok;
}

static void testSpi()
{
    // Look for the wire without SPI, so that broken SPI does not look like a missing wire
    pinMode(PIN_SPI1_MISO, INPUT_PULLUP);
    digitalWrite(PIN_SPI1_MOSI, LOW);
    pinMode(PIN_SPI1_MOSI, OUTPUT);
    delay(1);
    if (digitalRead(PIN_SPI1_MISO)) {
        Serial.println("SKIP SPI, MOSI and MISO are not connected");
        return;
    }
    SPI1.begin();
    SPI1.begin();
    int bad = 0;
    for (uint32_t hz : {4000000, 48000000})
        for (size_t size = 0; size <= 100; size++)
            bad += !loopback(SPISettings(hz, MSBFIRST, SPI_MODE0), size, size & 3, size >> 2 & 3);
    check("SPI lengths and offsets", bad == 0, bad);
    bad = 0;
    for (uint32_t hz : {100000, 250000, 400000, 1000000, 4000000, 10000000, 24000000})
        for (int mode = 0; mode < 4; mode++)
            bad += !loopback(SPISettings(hz, mode & 1 ? LSBFIRST : MSBFIRST, mode), 37, 0, 0);
    check("SPI clocks and modes", bad == 0, bad);

    uint8_t buffer[50];
    for (size_t i = 0; i < sizeof(buffer); i++)
        buffer[i] = i * 7;
    SPI1.beginTransaction(SPISettings());
    SPI1.transfer(buffer, sizeof(buffer));
    bool ok = SPI1.transfer(0x5A) == 0x5A && SPI1.transfer16(0x1234) == 0x1234;
    uint8_t filler[5];
    SPI1.transfer(nullptr, filler, sizeof(filler));
    SPI1.transfer(buffer, nullptr, 45);
    SPI1.transfer(buffer, nullptr, 5); // if this leaves bytes in the FIFO, the next one fails
    ok &= SPI1.transfer(0xC3) == 0xC3;
    delay(5); // sleeps with the transaction open
    ok &= SPI1.transfer(0x3C) == 0x3C;
    SPI1.endTransaction();
    for (size_t i = 0; i < sizeof(buffer); i++)
        ok &= buffer[i] == (uint8_t)(i * 7);
    for (uint8_t f : filler)
        ok &= f == 0xFF;
    check("SPI functions", ok);

    ok = SPI1.transfer(0x99) == 0x99; // without a transaction
    SPI1.endTransaction();            // not open, must do nothing
    noInterrupts();
    ok &= loopback(SPISettings(), 60, 0, 0);
    interrupts();
    SPI1.end();
    SPI1.end();
    ok &= SPI1.transfer(0x11) == 0xFF;
    SPI1.setPins(1, 2, 3);
    SPI1.begin();
    ok &= SPI1.transfer(0x11) == 0xFF;
    SPI1.setPins(PIN_SPI1_MISO, PIN_SPI1_SCK, PIN_SPI1_MOSI);
    SPI1.begin();
    ok &= loopback(SPISettings(), 33, 0, 0);
    check("SPI without transaction, end, wrong pins", ok);
    check("SPI has no power", !(*(volatile uint32_t *)0x40021008 & 0x7E));
}

// GetStatus of the SX1262
static void testRadio()
{
    digitalWrite(11, HIGH);
    pinMode(11, OUTPUT);
    digitalWrite(17, LOW);
    pinMode(17, OUTPUT);
    delay(1);
    digitalWrite(17, HIGH);
    delay(10);
    SPI.begin();
    SPI.beginTransaction(SPISettings(4000000, MSBFIRST, SPI_MODE0));
    digitalWrite(11, LOW);
    SPI.transfer(0xC0);
    uint8_t status = SPI.transfer(0);
    digitalWrite(11, HIGH);
    SPI.endTransaction();
    check("radio answers", status != 0 && status != 0xFF, status);
    SPI.end();
}

#define DEVICE 0x42

static uint8_t probe(uint8_t address)
{
    Wire.beginTransmission(address);
    return Wire.endTransmission();
}

static size_t readRegisters(uint8_t reg, uint8_t *data, size_t size, bool stop)
{
    Wire.beginTransmission(DEVICE);
    Wire.write(reg);
    if (Wire.endTransmission(stop))
        return 0;
    size_t n = Wire.requestFrom(DEVICE, size);
    for (size_t i = 0; i < n; i++)
        data[i] = Wire.read();
    return n;
}

// The emulator has a device on SPI1 with CS on pad 1 that only listens. run.py compares what it sees, because a
// loopback cannot find a wrong mode.
static void spiSettings()
{
    static const uint32_t clocks[] = {48000000, 20000000, 10000000, 8000000, 4000000, 400000, 250000, 100000};
    digitalWrite(1, HIGH);
    pinMode(1, OUTPUT);
    for (int i = 0; i < 8; i++) {
        SPI1.beginTransaction(SPISettings(clocks[i], i & 4 ? LSBFIRST : MSBFIRST, i & 3));
        digitalWrite(1, LOW);
        SPI1.transfer(0x01);
        digitalWrite(1, HIGH);
        SPI1.endTransaction();
        Serial.printf("SPI settings %d\r\n", i);
        delay(50);
    }
}

static void testWire()
{
    check("I2C before begin", probe(DEVICE) == 4);
    Wire.begin();
    Wire.begin();
    // Only write to the device if it is the right one. A GNSS module can have the same address.
    static uint8_t out[256], in[256];
    if (readRegisters(16, in, 2, true) != 2 || in[0] != 7 * 16 + 3 || in[1] != 7 * 17 + 3) {
        Serial.println("SKIP I2C, the device of the emulator is not there");
        return;
    }
    spiSettings();
    int found = 0;
    for (int address = 1; address < 0x7F; address++)
        found += probe(address) == 0;
    Serial.printf("I2C scan found %d devices\r\n", found);

    for (uint32_t hz : {100000, 400000}) {
        Wire.setClock(hz);
        int bad = 0;
        for (size_t size : {1, 2, 3, 4, 5, 31, 32, 33, 48, 64, 200, 255}) {
            for (size_t i = 0; i < size; i++)
                out[i] = random(256);
            Wire.beginTransmission(DEVICE);
            Wire.write((uint8_t)0);
            bad += Wire.write(out, size) != size;
            bad += Wire.endTransmission() != 0;
            memset(in, 0, sizeof(in));
            bad += readRegisters(0, in, size, size & 1) != size || memcmp(in, out, size);
        }
        check("I2C lengths", bad == 0, bad);
    }
    Wire.beginTransmission(DEVICE);
    Wire.write(out, 256);
    check("I2C too much data", Wire.write(1) == 0 && Wire.endTransmission() == 1);
    check("I2C limits", Wire.requestFrom(DEVICE, 0) == 0 && Wire.requestFrom(DEVICE, 300) == 256 && Wire.available() == 256);

    Wire.beginTransmission(0x30);
    Wire.write(1);
    Wire.write(2);
    uint8_t error = Wire.endTransmission();
    check("I2C no answer", error == 2 && Wire.requestFrom(0x30, 4) == 0 && Wire.available() == 0, error);
    check("I2C works after it", readRegisters(0, in, 8, true) == 8 && !memcmp(in, out, 8));

    Wire.beginTransmission(DEVICE); // keeps the bus, then does something else
    Wire.write(0);
    bool ok = Wire.endTransmission(false) == 0 && probe(DEVICE) == 0;
    Wire.beginTransmission(DEVICE);
    Wire.write(0);
    ok &= Wire.endTransmission(false) == 0;
    delay(5);
    ok &= Wire.requestFrom(DEVICE, 4) == 4 && Wire.read() == out[0];
    check("I2C keeps the bus", ok);
    // run.py makes the device fail after these lines
    Serial.println("I2C no answer in the data");
    delay(50);
    Wire.beginTransmission(DEVICE);
    Wire.write(out, 40);
    error = Wire.endTransmission();
    check("I2C stops in the data", error == 2, error);
    check("I2C works after it", readRegisters(0, in, 8, true) == 8);

    SPI1.beginTransaction(SPISettings()); // keeps the IO masters of both powered
    Serial.println("I2C holds the clock");
    delay(50);
    uint32_t start = millis();
    Wire.beginTransmission(DEVICE);
    Wire.write(out, 40);
    error = Wire.endTransmission();
    check("I2C timeout", error == 5 && millis() - start < 300, error);
    error = probe(DEVICE);
    check("I2C bus is blocked", error == 5, error);
    Serial.println("I2C lets go");
    delay(50);
    check("I2C works after a timeout", readRegisters(0, in, 100, true) == 100);
    SPI1.endTransaction();
    check("I2C has no power", !(*(volatile uint32_t *)0x40021008 & 0x7E));
}

static int fileJob(int n)
{
    char name[16], text[200];
    int bad = 0;
    sprintf(name, "/job%d", n);
    for (int i = 0; i < 8; i++) {
        memset(text, 'a' + i + n, sizeof(text));
        InternalFS.remove(name);
        File f = InternalFS.open(name, FILE_O_WRITE);
        for (int j = 0; j < 10; j++)
            bad += f.write((const uint8_t *)text, sizeof(text)) != sizeof(text);
        f.close();
        f = InternalFS.open(name);
        bad += f.size() != 2000;
        while (f.available())
            bad += f.read() != 'a' + i + n;
        f.close();
    }
    bad += !InternalFS.remove(name);
    return bad;
}

static void testFiles()
{
    File before = InternalFS.open("/x", FILE_O_WRITE);
    check("no file system before begin", !before && !InternalFS.exists("/") && InternalFS.usedBytes() == 0);
    uint32_t start = millis();
    bool ok = InternalFS.begin();
    Serial.printf("begin took %lu ms\r\n", millis() - start);
    check("file system", ok && InternalFS.begin() && InternalFS.totalBytes() == 98304, InternalFS.totalBytes());

    uint32_t starts = 0;
    File f = InternalFS.open("/starts");
    if (f)
        f.read(&starts, sizeof(starts));
    f.close();
    starts++;
    f = InternalFS.open("/starts.tmp", FILE_O_WRITE);
    f.truncate(0);
    f.write((const uint8_t *)&starts, sizeof(starts));
    f.close();
    check("rename over a file", InternalFS.rename("/starts.tmp", "/starts") && !InternalFS.exists("/starts.tmp"));
    Serial.printf("start %lu\r\n", starts);

    InternalFS.rmdir_r("/dir");
    ok = InternalFS.mkdir("/dir/sub") && InternalFS.mkdir("/dir/sub") && InternalFS.mkdir("/");
    f = InternalFS.open("/dir/a.txt", FILE_O_WRITE);
    f.print("hello");
    f.close();
    f = InternalFS.open("/dir/a.txt", FILE_O_WRITE);
    f.print(" world");
    ok &= f.size() == 11 && f.seek(6) && f.read() == 'w' && f.peek() == 'o' && f.position() == 7;
    f.close();
    f = InternalFS.open("/dir/a.txt");
    ok &= !strcmp(f.name(), "a.txt") && f.readString() == "hello world" && f.write('x') == 0 && !f.truncate(1);
    f.close();
    ok &= f.size() == 0 && f.read() == -1 && f.write('x') == 0 && !f.seek(0); // closed
    check("append, seek, read", ok);

    File dir = InternalFS.open("/dir");
    int files = 0, dirs = 0;
    while (File entry = dir.openNextFile()) {
        entry.isDirectory() ? dirs++ : files++;
        entry.close();
    }
    dir.close();
    check("directory", files == 1 && dirs == 1);
    check("remove a tree", !InternalFS.rmdir("/dir") && InternalFS.rmdir_r("/dir") && !InternalFS.exists("/dir"));

    int bad = inTwoTasks(fileJob);
    check("files in two tasks", bad == 0, bad);

    uint32_t us = micros();
    TickType_t tick = xTaskGetTickCount();
    f = InternalFS.open("/big", FILE_O_WRITE);
    for (int i = 0; i < 40; i++)
        f.write((const uint8_t *)__fs_start__ - 20000 + i * 500, 500); // some of the firmware
    f.close();
    us = micros() - us;
    delay(2);
    tick = xTaskGetTickCount() - tick;
    f = InternalFS.open("/big");
    bad = f.size() != 20000;
    for (int i = 0; f.available(); i++)
        bad += f.read() != *(__fs_start__ - 20000 + i);
    f.seek(0); // to the end of the first page, then into the second one
    for (int i = 0; i < 8192; i++)
        f.read();
    f.seek(16000);
    bad += f.read() != *(__fs_start__ - 20000 + 16000);
    f.close();
    InternalFS.remove("/big");
    check("20 KB file, ms", bad == 0, us / 1000);
    long late = (long)(us / 1000) - (long)(tick * 1000 / 1024);
    check("no time lost by writing", labs(late) < 6, late);
}

void setup()
{
    Serial.begin(115200);
    Serial.println("\r\nperipherals");
    s_done = xSemaphoreCreateCounting(2, 0);
    testInterrupts();
    testWakeup();
    testAnalog();
    testRandom();
    testPulse();
    testSpi();
    testRadio();
    testWire();
    testFiles();
    Serial.printf("peripherals done, %d failed\r\n", s_failed);
}

void loop()
{
    delay(1000);
}
