// SPDX-License-Identifier: LGPL-2.1-or-later
// Tests the core on the board or in Renode (test/renode/run.py). Prints PASS or FAIL for each test.
#include <Arduino.h>
#include <am_mcu_apollo.h>
#include <limits.h>
#include <malloc.h>
#include <soc/soc.h>
#include <sys/time.h>

static int s_failed;

static void check(const char *name, bool ok, long detail = 0)
{
    if (!ok)
        s_failed++;
    Serial.printf("%s %s (%ld)\r\n", ok ? "PASS" : "FAIL", name, detail);
}

// Runs f in two more tasks and waits for both. Returns the sum of the results.
static SemaphoreHandle_t s_done;
static volatile int s_result;

struct Job {
    int (*f)(int);
    int arg;
};

static void jobTask(void *p)
{
    Job job = *(Job *)p;
    int result = job.f(job.arg);
    taskENTER_CRITICAL();
    s_result += result;
    taskEXIT_CRITICAL();
    xSemaphoreGive(s_done);
    vTaskDelete(nullptr);
}

static int inTwoTasks(int (*f)(int))
{
    static Job jobs[2];
    s_result = 0;
    for (int i = 0; i < 2; i++) {
        jobs[i] = {f, i};
        xTaskCreate(jobTask, "job", 1024, &jobs[i], 1, nullptr);
    }
    xSemaphoreTake(s_done, portMAX_DELAY);
    xSemaphoreTake(s_done, portMAX_DELAY);
    return s_result;
}

static void testDelay()
{
    long worst = 0;
    bool early = false;
    for (uint32_t ms = 1; ms <= 40; ms++) {
        delayMicroseconds(ms * 37); // start at different points of a tick
        uint32_t start = micros();
        delay(ms);
        long late = micros() - start - ms * 1000;
        early |= late < -31; // one step of micros()
        worst = max(worst, late);
    }
    check("delay is never short", !early);
    // One tick for rounding up, one more if a tick comes just before the kernel call
    check("delay is at most two ticks late", worst < 2100, worst);

    // Calls around the moment of the tick, when the timer and the tick count do not fit together
    worst = 0;
    for (int i = 0; i < 3000; i++) {
        delayMicroseconds(930 + i % 60);
        for (volatile int j = i % 11; j; j = j - 1)
            ;
        uint32_t start = micros();
        delay(1);
        worst = max(worst, (long)(micros() - start));
    }
    check("delay at the tick", worst < 3100, worst); // one tick more if it comes just before the kernel call

    uint32_t start = micros();
    for (int i = 0; i < 100; i++)
        delay(0);
    check("delay(0) returns at once", micros() - start < 5000, micros() - start);
}

static void testClocks()
{
    uint32_t last = millis(), start = last;
    bool backwards = false;
    while (millis() - start < 200) {
        // micros() reads the timer, which must not put millis() ahead of itself
        micros();
        uint32_t now = millis();
        backwards |= (int32_t)(now - last) < 0;
        last = now;
    }
    check("millis never goes back", !backwards);

    TickType_t tick = xTaskGetTickCount();
    uint32_t us = micros();
    noInterrupts();
    uint32_t ms = millis();
    TickType_t masked = xTaskGetTickCount();
    delayMicroseconds(50000);
    ms = millis() - ms;
    masked = xTaskGetTickCount() - masked;
    interrupts();
    check("millis runs with interrupts off", ms >= 47 && ms <= 53, ms);
    check("interrupts stay off", masked == 0, masked);
    delay(10);
    tick = xTaskGetTickCount() - tick;
    us = micros() - us;
    long error = (long)(tick * 1000000ULL / configTICK_RATE_HZ) - (long)us;
    check("ticks catch up", labs(error) < 2100, error);

    // Uptime, from the same counts as micros()
    timeval tv{};
    bool ok = gettimeofday(&tv, nullptr) == 0;
    us = micros();
    long behind = (long)(us - (uint32_t)(tv.tv_sec * 1000000ULL + tv.tv_usec));
    check("gettimeofday gives the uptime", ok && tv.tv_usec < 1000000 && behind >= 0 && behind < 1000, behind);
}

// soc_power_off() sleeps through this. An old compare that matches while it sets the new ones must not end the sleep,
// and a compare that has matched before must not keep the chip awake.
static void testMaskedSleep()
{
    long shortest = LONG_MAX;
    uint32_t mostSleeps = 0;
    Serial.flush();
    noInterrupts();
    // Only the timer, as in soc_power_off(). A pending interrupt of the UART would keep the chip awake.
    uint32_t enabled[sizeof(NVIC->ISER) / sizeof(NVIC->ISER[0])];
    for (unsigned i = 0; i < sizeof(enabled) / sizeof(enabled[0]); i++) {
        enabled[i] = NVIC->ISER[i];
        NVIC->ICER[i] = ~0u;
    }
    NVIC_EnableIRQ(STIMER_CMPR0_IRQn);
    NVIC_EnableIRQ(STIMER_CMPR1_IRQn);
    for (uint32_t us = 0; us <= 90; us++) {
        am_hal_stimer_compare_delta_set(1, 2); // matches 31 to 61 us from now
        delayMicroseconds(us);
        uint32_t start = am_hal_stimer_counter_get(), sleeps = g_am_hal_sysctrl_sleep_count;
        tick_sleep_masked(100);
        shortest = min(shortest, (long)(am_hal_stimer_counter_get() - start));
        mostSleeps = max(mostSleeps, g_am_hal_sysctrl_sleep_count - sleeps);
    }
    for (unsigned i = 0; i < sizeof(enabled) / sizeof(enabled[0]); i++)
        NVIC->ISER[i] = enabled[i];
    interrupts();
    check("masked sleep is never short", shortest >= 100, shortest);
    check("masked sleep stays asleep", mostSleeps <= 2, mostSleeps);
}

static void timerCallback(TimerHandle_t timer)
{
    ++*(volatile int *)pvTimerGetTimerID(timer);
}

static void testTimer()
{
    volatile int count = 0;
    TimerHandle_t timer = xTimerCreate("t", pdMS_TO_TICKS(50), pdTRUE, (void *)&count, timerCallback);
    xTimerStart(timer, 0);
    delay(1025);
    xTimerDelete(timer, portMAX_DELAY);
    delay(5);
    check("software timer", count >= 20 && count <= 21, count);
}

static int floatJob(int n)
{
    int bad = 0;
    for (int i = 0; i < 300; i++) {
        float x = n + 1;
        for (int j = 0; j < 50; j++) {
            x = x * 1.5f;
            if (j % 10 == 0)
                taskYIELD();
        }
        for (int j = 0; j < 50; j++)
            x = x / 1.5f;
        bad += fabsf(x - (n + 1)) > 0.001f;

        char text[32];
        snprintf(text, sizeof(text), "%.6f", (n ? 3.25 : 1234567.875) + i);
        bad += fabs(strtod(text, nullptr) - ((n ? 3.25 : 1234567.875) + i)) > 1e-6;
    }
    return bad;
}

static int mallocJob(int n)
{
    int bad = 0;
    for (int i = 0; i < 500; i++) {
        size_t size = 16 + (i * 37 + n * 11) % 400;
        uint8_t *p = (uint8_t *)malloc(size);
        memset(p, i, size);
        if (i % 8 == 0)
            taskYIELD();
        p = (uint8_t *)realloc(p, size * 2);
        for (size_t j = 0; j < size; j++)
            bad += p[j] != (uint8_t)i;
        free(p);
    }
    return bad;
}

static volatile int s_constructed;

struct Slow {
    Slow()
    {
        delay(20);
        s_constructed++;
    }
};

static int staticJob(int)
{
    static Slow slow;
    return s_constructed == 1 ? 0 : 1; // must be complete for both tasks
}

static void testTasks()
{
    int bad = inTwoTasks(floatJob);
    check("floats in two tasks", bad == 0, bad);

    delay(10);
    size_t before = mallinfo().uordblks;
    bad = inTwoTasks(mallocJob);
    check("malloc in two tasks", bad == 0, bad);
    delay(10); // the idle task frees the memory of deleted tasks
    check("no memory lost", mallinfo().uordblks == before, mallinfo().uordblks - before);

    bad = inTwoTasks(staticJob);
    check("static is constructed once", bad == 0 && s_constructed == 1, s_constructed);

    void *volatile p = malloc(1 << 20);
    check("malloc fails without memory", p == nullptr);
}

static void testString()
{
    String s("ab");
    for (int i = 0; i < 5; i++)
        s += s;
    check("string added to itself", s.length() == 64 && s.startsWith("abab") && s.endsWith("ab"), s.length());
    check("string from a large float", String(3.0e38f, 2).length() == 42, String(3.0e38f, 2).length());
    check("string from a float", String(-1.5f, 3) == "-1.500");
    String moved(std::move(s));
    check("moved string", moved.length() == 64 && s.length() == 0);
}

static void testPins()
{
    pinMode(LED_BUILTIN, OUTPUT);
    digitalWrite(LED_BUILTIN, HIGH);
    bool high = digitalRead(LED_BUILTIN) == HIGH;
    digitalWrite(LED_BUILTIN, LOW);
    check("output pin", high && digitalRead(LED_BUILTIN) == LOW);
}

static int writeJob(int n)
{
    static char block[2][704];
    char *b = block[n];
    memset(b, n ? 'b' : 'a', 703);
    b[0] = '<';
    b[1] = n ? 'B' : 'A';
    b[702] = '>';
    for (int i = 0; i < 4; i++)
        if (Serial.write((uint8_t *)b, 703) != 703)
            return 1;
    return 0;
}

static void testSerial()
{
    Serial.flush();
    uint32_t start = micros();
    Serial.print("0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789\r\n");
    Serial.flush();
    long us = micros() - start;
    check("flush waits for 102 characters", us > 8500 && us < 10500, us);

    check("blocks of two tasks", inTwoTasks(writeJob) == 0);
    Serial.println();

    noInterrupts();
    for (int i = 0; i < 8; i++)
        Serial.println("This text is sent with interrupts off and is longer than the buffer in total.");
    Serial.flush();
    interrupts();

    Serial.end();
    bool closed = !Serial && Serial.write('x') == 0;
    Serial.setPins(0, 0);
    Serial.begin(115200);
    bool refused = !Serial;
    Serial.setPins(PIN_SERIAL_RX, PIN_SERIAL_TX);
    Serial.begin(115200);
    check("closed port takes nothing", closed);
    check("wrong pins are refused", refused);
}

void setup()
{
    Serial.begin(115200);
    Serial.println("\r\nselftest");
    s_done = xSemaphoreCreateCounting(2, 0);
    testDelay();
    testClocks();
    testMaskedSleep();
    testTimer();
    testTasks();
    testString();
    testPins();
    testSerial();
    Serial.printf("stack left: loop %lu words\r\n", uxTaskGetStackHighWaterMark(nullptr));
    Serial.printf("selftest done, %d failed\r\n", s_failed);
}

void loop()
{
    delay(1000);
}
