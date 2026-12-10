// SPDX-License-Identifier: Apache-2.0
//
// Ambiq: keeps the bonds of the NimBLE host in the internal file system of the core, in place of the Mynewt config
// store (ble_store_config_conf.c) or the NVS of the ESP32 (ble_store_nvs.c). One file per table in the root directory,
// since every directory takes two flash pages. A file whose record size differs (another NimBLE version) is ignored.

#include "nimble/porting/nimble/include/syscfg/syscfg.h"

#if defined(ARDUINO_ARCH_AMBIQ) && MYNEWT_VAL(BLE_STORE_CONFIG_PERSIST)

#include "ble_store_config_priv.h"
#include "nimble/nimble/host/include/host/ble_hs.h"
#include <InternalFileSystem.h>
#include <stdio.h>

using namespace Adafruit_LittleFS_Namespace;

extern "C" uint16_t ble_store_config_our_bond_count;
extern "C" uint16_t ble_store_config_peer_bond_count;

namespace
{
struct Header {
    uint32_t magic;
    uint16_t size;
    uint16_t count;
};
constexpr uint32_t MAGIC = 0x3153424E; // "NBS1"

// Written to a temporary file and renamed over the old one, so a power loss keeps the old table
int save(const char *name, const void *table, size_t size, int count)
{
    if (!InternalFS.begin())
        return BLE_HS_ESTORE_FAIL;
    char path[32], tmp[36];
    snprintf(path, sizeof(path), "/nimble_%s", name);
    snprintf(tmp, sizeof(tmp), "%s.tmp", path);
    InternalFS.remove(tmp);
    File f = InternalFS.open(tmp, FILE_O_WRITE);
    if (!f)
        return BLE_HS_ESTORE_FAIL;
    Header header = {MAGIC, (uint16_t)size, (uint16_t)count};
    size_t bytes = size * count;
    bool ok = f.write((const uint8_t *)&header, sizeof(header)) == sizeof(header) &&
              f.write((const uint8_t *)table, bytes) == bytes;
    f.close();
    if (!ok || !InternalFS.rename(tmp, path)) {
        InternalFS.remove(tmp);
        return BLE_HS_ESTORE_FAIL;
    }
    return 0;
}

int load(const char *name, void *table, size_t size, int max)
{
    char path[32];
    snprintf(path, sizeof(path), "/nimble_%s", name);
    File f = InternalFS.open(path, FILE_O_READ);
    if (!f)
        return 0;
    Header header;
    int count = 0;
    if (f.read((uint8_t *)&header, sizeof(header)) == sizeof(header) && header.magic == MAGIC && header.size == size &&
        header.count <= max && f.read((uint8_t *)table, size * header.count) == (int)(size * header.count))
        count = header.count;
    f.close();
    return count;
}

uint16_t highestBondCount(const ble_store_value_sec *secs, int count)
{
    uint16_t highest = 0;
    for (int i = 0; i < count; i++)
        if (secs[i].bond_count > highest)
            highest = secs[i].bond_count;
    return highest;
}
} // namespace

#define SAVE(name, table, count) save(name, table, sizeof(table[0]), count)
#define LOAD(name, table) load(name, table, sizeof(table[0]), sizeof(table) / sizeof(table[0]))

extern "C" {

int ble_store_config_persist_our_secs(void)
{
    return SAVE("our_secs", ble_store_config_our_secs, ble_store_config_num_our_secs);
}

int ble_store_config_persist_peer_secs(void)
{
    return SAVE("peer_secs", ble_store_config_peer_secs, ble_store_config_num_peer_secs);
}

int ble_store_config_persist_cccds(void)
{
    return SAVE("cccds", ble_store_config_cccds, ble_store_config_num_cccds);
}

int ble_store_config_persist_csfcs(void)
{
    return SAVE("csfcs", ble_store_config_csfcs, ble_store_config_num_csfcs);
}

int ble_store_config_persist_rpa_recs(void)
{
    return SAVE("rpa_recs", ble_store_config_rpa_recs, ble_store_config_num_rpa_recs);
}

int ble_store_config_persist_local_irk(void)
{
    return SAVE("local_irks", ble_store_config_local_irks, ble_store_config_num_local_irks);
}

void ble_store_config_conf_init(void)
{
    if (!InternalFS.begin())
        return;
    ble_store_config_num_our_secs = LOAD("our_secs", ble_store_config_our_secs);
    ble_store_config_num_peer_secs = LOAD("peer_secs", ble_store_config_peer_secs);
    ble_store_config_num_cccds = LOAD("cccds", ble_store_config_cccds);
    ble_store_config_num_csfcs = LOAD("csfcs", ble_store_config_csfcs);
    ble_store_config_num_rpa_recs = LOAD("rpa_recs", ble_store_config_rpa_recs);
    ble_store_config_num_local_irks = LOAD("local_irks", ble_store_config_local_irks);
    ble_store_config_our_bond_count = highestBondCount(ble_store_config_our_secs, ble_store_config_num_our_secs);
    ble_store_config_peer_bond_count = highestBondCount(ble_store_config_peer_secs, ble_store_config_num_peer_secs);
}
}

#endif
