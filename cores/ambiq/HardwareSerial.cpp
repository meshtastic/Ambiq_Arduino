// SPDX-License-Identifier: LGPL-2.1-or-later
//
// The HAL sets the UART up, see soc_uart_open(). Data goes through the registers directly, which are the same on all
// parts. The transfer functions of the HAL drop good bytes after a receive error and can stall the transmitter.
#include "HardwareSerial.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"
#include "soc/soc.h"

HardwareSerial Serial(0, PIN_SERIAL_RX, PIN_SERIAL_TX);
#ifdef PIN_SERIAL1_TX
HardwareSerial Serial1(1, PIN_SERIAL1_RX, PIN_SERIAL1_TX);
#endif

// Not in the class, where constexpr objects would put them into flash as well
static uint8_t s_rx[2][SERIAL_BUFFER_SIZE], s_tx[2][SERIAL_BUFFER_SIZE];
static StaticSemaphore_t s_mutexBuffer[2];
static SemaphoreHandle_t s_mutex[2];

namespace
{
// For the buffers and registers, which any context can use
struct IrqLock {
    uint32_t primask = __get_PRIMASK();
    IrqLock() { __disable_irq(); }
    ~IrqLock() { __set_PRIMASK(primask); }
};

// Keeps the output of one write() together and end() away from it. Only tasks can wait, others go ahead.
struct TaskLock {
    SemaphoreHandle_t mutex;
    TaskLock(SemaphoreHandle_t m) : mutex(can_block() ? m : nullptr)
    {
        if (mutex)
            xSemaphoreTakeRecursive(mutex, portMAX_DELAY);
    }
    ~TaskLock()
    {
        if (mutex)
            xSemaphoreGiveRecursive(mutex);
    }
};
} // namespace

static uint16_t next(uint16_t i)
{
    return i + 1 == SERIAL_BUFFER_SIZE ? 0 : i + 1;
}

static int used(uint16_t head, uint16_t tail)
{
    return (head + SERIAL_BUFFER_SIZE - tail) % SERIAL_BUFFER_SIZE;
}

void HardwareSerial::setPins(uint8_t rxPin, uint8_t txPin)
{
    _rxPin = rxPin;
    _txPin = txPin;
}

void HardwareSerial::begin(unsigned long baud, uint16_t format)
{
    if (!s_mutex[_port])
        s_mutex[_port] = xSemaphoreCreateRecursiveMutexStatic(&s_mutexBuffer[_port]);
    TaskLock lock(s_mutex[_port]);
    shutDown();

    if (!soc_uart_open(_port, baud, format, _rxPin, _txPin))
        return;
    _openRxPin = _rxPin;
    _openTxPin = _txPin;
    _rxHead = _rxTail = _txHead = _txTail = 0;

    // Bytes from before a restart can still be in the FIFO. The interrupt only comes when the FIFO fills up to its
    // trigger level, so it must start below.
    while (!(UARTn(_port)->FR & UART0_FR_RXFE_Msk))
        (void)UARTn(_port)->DR;
    UARTn(_port)->IER = UART0_IER_RXIM_Msk | UART0_IER_RTIM_Msk;
    _open = true; // last, because output from an interrupt changes IER
    IRQn_Type irq = _port ? UART1_IRQn : UART0_IRQn;
    NVIC_SetPriority(irq, configLIBRARY_LOWEST_INTERRUPT_PRIORITY - 1);
    NVIC_EnableIRQ(irq);
}

void HardwareSerial::end()
{
    TaskLock lock(s_mutex[_port]);
    shutDown();
}

void HardwareSerial::shutDown()
{
    if (!_open)
        return;
    flush();
    NVIC_DisableIRQ(_port ? UART1_IRQn : UART0_IRQn);
    {
        IrqLock lock;
        _open = false;
    }
    soc_uart_close(_port, _openRxPin, _openTxPin);
}

int HardwareSerial::available()
{
    IrqLock lock;
    return used(_rxHead, _rxTail);
}

int HardwareSerial::peek()
{
    IrqLock lock;
    return _rxHead == _rxTail ? -1 : s_rx[_port][_rxTail];
}

int HardwareSerial::read()
{
    IrqLock lock;
    if (_rxHead == _rxTail)
        return -1;
    uint8_t c = s_rx[_port][_rxTail];
    _rxTail = next(_rxTail);
    return c;
}

int HardwareSerial::availableForWrite()
{
    IrqLock lock;
    return _open ? SERIAL_BUFFER_SIZE - 1 - used(_txHead, _txTail) : 0;
}

// Moves bytes from the buffer to the FIFO. Returns true if everything is sent.
bool HardwareSerial::pump()
{
    IrqLock lock;
    if (!_open)
        return true;
    UART0_Type *uart = UARTn(_port);
    while (_txTail != _txHead && !(uart->FR & UART0_FR_TXFF_Msk)) {
        uart->DR = s_tx[_port][_txTail];
        _txTail = next(_txTail);
    }
    // The interrupt comes when the FIFO drains to its trigger level, not while it is empty. If bytes are left here, the
    // FIFO is full and the interrupt will come.
    bool empty = _txTail == _txHead;
    if (empty)
        uart->IER &= ~UART0_IER_TXIM_Msk;
    else
        uart->IER |= UART0_IER_TXIM_Msk;
    return empty && !(uart->FR & UART0_FR_BUSY_Msk);
}

size_t HardwareSerial::write(const uint8_t *buffer, size_t size)
{
    TaskLock lock(s_mutex[_port]);
    size_t n = 0;
    while (n < size && _open) {
        bool full;
        {
            IrqLock irqLock;
            full = next(_txHead) == _txTail;
            if (!full) {
                s_tx[_port][_txHead] = buffer[n++];
                _txHead = next(_txHead);
            }
        }
        if (full) {
            pump();
            if (!availableForWrite() && can_block())
                vTaskDelay(1);
        }
    }
    pump();
    return n;
}

void HardwareSerial::flush()
{
    while (!pump())
        if (can_block())
            vTaskDelay(1);
}

// The upload tool of RAK's bootloader sends "AT+BOOT\r\n" to the firmware. Only after 50 ms of silence, so that the
// same bytes inside other data (Meshtastic's serial API) do not count.
static void watchBootCommand(uint8_t c)
{
    static const char command[] = "AT+BOOT\r";
    static unsigned matched;
    static TickType_t last;
    TickType_t now = xTaskGetTickCountFromISR();
    bool quiet = now - last >= pdMS_TO_TICKS(50);
    last = now;
    matched = c == command[matched] ? matched + 1 : c == command[0] && quiet;
    if (matched == 1 && !quiet)
        matched = 0;
    if (!command[matched]) {
        matched = 0;
        soc_enter_bootloader();
    }
}

void HardwareSerial::irqHandler()
{
    UART0_Type *uart = UARTn(_port);
    uart->IEC = uart->IES; // before the FIFOs are served, so that no new event gets lost
    while (!(uart->FR & UART0_FR_RXFE_Msk)) {
        uint32_t data = uart->DR;
        if (data & UART0_DR_BEDATA_Msk) // a break, not a character
            continue;
        if (this == &Serial)
            watchBootCommand(data);
        if (next(_rxHead) != _rxTail) {
            s_rx[_port][_rxHead] = data;
            _rxHead = next(_rxHead);
        }
    }
    pump();
    (void)uart->MIS; // the write to IEC must arrive before the handler returns, or it runs again
}

extern "C" void UART0_IRQHandler()
{
    Serial.irqHandler();
}

#ifdef PIN_SERIAL1_TX
extern "C" void UART1_IRQHandler()
{
    Serial1.irqHandler();
}
#endif
