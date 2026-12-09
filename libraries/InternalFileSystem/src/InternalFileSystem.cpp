// SPDX-License-Identifier: LGPL-2.1-or-later
#include "InternalFileSystem.h"
#include "soc/soc.h"

static int fsRead(const struct lfs_config *c, lfs_block_t block, lfs_off_t offset, void *buffer, lfs_size_t size)
{
    memcpy(buffer, __fs_start__ + block * c->block_size + offset, size);
    return 0;
}

// After LFS_ERR_CORRUPT littlefs takes another block. Any other error would make each later write fail.

static int fsProgram(const struct lfs_config *c, lfs_block_t block, lfs_off_t offset, const void *buffer, lfs_size_t size)
{
    return soc_fs_program(block * c->block_size + offset, buffer, size) ? 0 : LFS_ERR_CORRUPT;
}

static int fsErase(const struct lfs_config *c, lfs_block_t block)
{
    return soc_fs_erase(block * c->block_size) ? 0 : LFS_ERR_CORRUPT;
}

static int fsSync(const struct lfs_config *)
{
    return 0;
}

// Static buffers: if mount ran out of memory, begin() would format a good file system
#define CACHE_SIZE 1024 // smaller files are stored in their directory. Must not become smaller in an update
static uint32_t s_readBuffer[CACHE_SIZE / 4], s_programBuffer[CACHE_SIZE / 4], s_lookahead[2];

static const struct lfs_config s_config = {
    .context = nullptr,
    .read = fsRead,
    .prog = fsProgram,
    .erase = fsErase,
    .sync = fsSync,
    .read_size = 16,
    .prog_size = 16, // the minimum of the MRAM in Apollo510
    .block_size = SOC_FS_PAGE_SIZE,
    .block_count = (lfs_size_t)(__fs_end__ - __fs_start__) / SOC_FS_PAGE_SIZE,
    .block_cycles = 500,
    .cache_size = CACHE_SIZE,
    .lookahead_size = sizeof(s_lookahead),
    .compact_thresh = 0,
    .read_buffer = s_readBuffer,
    .prog_buffer = s_programBuffer,
    .lookahead_buffer = s_lookahead,
};

InternalFileSystem InternalFS;

InternalFileSystem::InternalFileSystem() : Adafruit_LittleFS(&s_config) {}

bool InternalFileSystem::begin()
{
    _lockFS(); // around all steps, or two tasks could format after each other
    bool ok = Adafruit_LittleFS::begin() || (format() && Adafruit_LittleFS::begin());
    _unlockFS();
    return ok;
}

Adafruit_LittleFS_Namespace::File::File() : File(InternalFS) {}
