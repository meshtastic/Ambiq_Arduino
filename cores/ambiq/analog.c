// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Arduino.h"
#include "soc/soc.h"
#include <errno.h>

static unsigned s_reference = AR_DEFAULT;
static int s_bits = 10;

void analogReference(uint32_t reference)
{
    s_reference = reference;
}

void analogReadResolution(int bits)
{
    s_bits = constrain(bits, 1, 16);
}

// One task at a time. The others wait, at most 1.5 ms.
static bool read_adc(unsigned channel, unsigned reference, uint16_t *samples, unsigned count)
{
    bool running = xTaskGetSchedulerState() != taskSCHEDULER_NOT_STARTED;
    if (running)
        vTaskSuspendAll();
    bool ok = soc_adc_read(channel, reference, samples, count);
    if (running)
        xTaskResumeAll();
    return ok;
}

uint32_t analogRead(uint32_t pin)
{
    uint16_t sample;
    int channel = soc_adc_channel(pin);
    if (channel < 0 || !read_adc(channel, s_reference, &sample, 1))
        return 0;
    return s_bits < 14 ? sample >> (14 - s_bits) : sample << (s_bits - 14);
}

// Seed material for keys, behind getentropy() and arc4random() of libc. Apollo3 has no random number generator, so this
// hashes the noise of the ADC: 4096 samples for 32 bytes, about 25 ms. SHA-256 needs 0.08 bits of min-entropy per sample;
// one RAK11720 measured about 5 (the random example of platform-ambiq).
__attribute__((used)) int _getentropy(void *buffer, size_t size)
{
    static uint32_t s_calls;
    if (size > 256) {
        errno = EINVAL;
        return -1;
    }
    struct {
        uint8_t hash[32];
        uint32_t chipId[2], call, offset;
        uint16_t samples[256];
    } block;
    uint8_t *out = buffer;
    uint32_t call = __atomic_fetch_add(&s_calls, 1, __ATOMIC_RELAXED);
    bool ok = true;

    for (size_t done = 0; done < size && ok; done += sizeof(block.hash)) {
        memset(&block, 0, sizeof(block));
        soc_chip_id(block.chipId);
        block.call = call;
        block.offset = done;
        for (int i = 0; i < 16 && ok; i++) {
            ok = read_adc(soc_adc_noise_channel(), AR_INTERNAL_1_5, block.samples, 256);
            int changes = 0;
            for (int j = 1; j < 256; j++)
                changes += block.samples[j] != block.samples[j - 1];
            ok = ok && changes >= 16; // without noise there is no entropy
            sha256(&block, sizeof(block), block.hash);
        }
        if (ok)
            memcpy(out + done, block.hash, size - done < sizeof(block.hash) ? size - done : sizeof(block.hash));
    }
    explicit_bzero(&block, sizeof(block));
    if (!ok) {
        explicit_bzero(buffer, size);
        errno = EIO;
        return -1;
    }
    return 0;
}
