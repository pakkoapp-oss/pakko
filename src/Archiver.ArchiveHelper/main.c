/*
 * T-F470: Pakko's reader over Windows' own libarchive (C:\Windows\System32\archiveint.dll).
 * Runs inside the Pakko.TarSandbox AppContainer with the archive on stdin. Imports only
 * kernel32.dll: a process that loads user32 or ole32 fails to start (0xC0000142) in an
 * AppContainer without a desktop (docs/DECISIONS.md, "T-F468 research done").
 *
 * No name from the archive ever becomes a path here: a selected regular file is written as
 * out\<index>, and Pakko lays the files out itself. Protocol: docs/ARCHITECTURE.md, "Archive helper".
 */
#include <Windows.h>
#include <locale.h>

typedef __int64 la_int64_t;
typedef __int64 la_ssize_t;
typedef la_ssize_t(__cdecl *read_cb)(void *, void *, const void **);
typedef la_int64_t(__cdecl *seek_cb)(void *, void *, la_int64_t, int);
typedef int(__cdecl *support_fn)(void *);

#define ARCHIVE_EOF 1
#define ARCHIVE_OK 0
#define ARCHIVE_WARN (-20)
#define AE_IFREG 0100000u

#define EXIT_DONE 0
#define EXIT_ARCHIVE 1
#define EXIT_USAGE 2
#define EXIT_LOAD 3
#define EXIT_EXPORT 4
#define EXIT_SELECTION 5
#define EXIT_WRITE 6
#define EXIT_CAPABILITY 7

#define FAIL_OFFSET (-1)
#define FAIL_OVERRUN (-2)
#define FAIL_TOTAL (-3)
#define FAIL_OPTION (-4)
#define FAIL_NOT_REGULAR (-5)
#define FAIL_SELECTION_LEFT (-6)
#define FAIL_NO_READER (-7)
#define FAIL_FRAME (-8)
#define FAIL_SHORT_INPUT (-9)
#define FAIL_SHORT_WRITE (-10)
#define FAIL_NO_WRITER (-11)
/* T-F576 stage C: no format Pakko named recognised the data (libarchive's ARCHIVE_ERRNO_FILE_FORMAT at
   open), told apart from damage; and a --locale the C runtime would not take. */
#define FAIL_UNRECOGNIZED (-12)
#define FAIL_LOCALE (-13)

/* archive.h's ARCHIVE_ERRNO_FILE_FORMAT where there is no EFTYPE: EILSEQ, 42 in the Windows CRT. */
#define ARCHIVE_ERRNO_FILE_FORMAT 42

/* T-F576 stage C: what head gives of a stream's start: far enough for an ISO 9660 or UDF image's
   volume descriptors (sector 16 and the 15 after it, 2048 bytes each), which Pakko reads. */
#define HEAD_BYTES 65536

#define AE_IFDIR 0040000u
#define MAX_NAME_UNITS 32767u
#define FRAME_FILE 'F'
#define FRAME_DIR 'D'
#define FRAME_END 'Z'
/* T-F616: raw's one entry as chunks of unknown total ("u32 length, bytes", a 0 length ends it), so
   Pakko need not know the sum before it has opened every file; Pakko writes the 7z around it. */
#define FRAME_STREAM 'S'

/* T-F479: in test, how far an entry's read must grow before Pakko hears of it again ("P"). */
#define PROGRESS_STEP (1u << 20)

#define MAX_SELECTED 4000000u
#define MAX_SELECTION_BYTES (MAX_SELECTED * 21u)

static HANDLE g_in;
static HANDLE g_out;
static int g_outFailed;
static unsigned char g_inBuf[1 << 16];
static char g_outBuf[1 << 16];
static DWORD g_outLen;

static void flush_out(void)
{
    DWORD off = 0;
    while (!g_outFailed && off < g_outLen) {
        DWORD n = 0;
        if (!WriteFile(g_out, g_outBuf + off, g_outLen - off, &n, NULL) || n == 0)
            g_outFailed = 1;
        off += n;
    }
    g_outLen = 0;
}

static void put(const char *s, DWORD len)
{
    while (len > 0) {
        const DWORD room = (DWORD)sizeof g_outBuf - g_outLen;
        const DWORD k = len < room ? len : room;
        CopyMemory(g_outBuf + g_outLen, s, k);
        g_outLen += k;
        s += k;
        len -= k;
        if (g_outLen >= (DWORD)sizeof g_outBuf)
            flush_out();
    }
}

static void put_str(const char *s) { put(s, (DWORD)lstrlenA(s)); }

static const char HEX[] = "0123456789ABCDEF";

static void put_u64(unsigned __int64 v)
{
    char t[24];
    int i = (int)sizeof t;
    do {
        t[--i] = (char)('0' + (int)(v % 10));
        v /= 10;
    } while (v != 0 && i > 0);
    put(t + i, (DWORD)((int)sizeof t - i));
}

static void put_i64(__int64 v)
{
    if (v < 0) {
        put("-", 1);
        put_u64((unsigned __int64)0 - (unsigned __int64)v);
    } else {
        put_u64((unsigned __int64)v);
    }
}

/* "-" for NULL, "." for empty, else two hex digits per byte. */
static void put_hex8(const char *s)
{
    if (s == NULL) { put("-", 1); return; }
    if (*s == 0) { put(".", 1); return; }
    for (; *s != 0; s++) {
        const unsigned char c = (unsigned char)*s;
        const char t[2] = { HEX[c >> 4], HEX[c & 15] };
        put(t, 2);
    }
}

/* "-" for NULL, "." for empty, else four hex digits per UTF-16 code unit. */
static void put_hex16(const wchar_t *s)
{
    if (s == NULL) { put("-", 1); return; }
    if (*s == 0) { put(".", 1); return; }
    for (; *s != 0; s++) {
        const unsigned v = (unsigned short)*s;
        const char t[4] = { HEX[(v >> 12) & 15], HEX[(v >> 8) & 15], HEX[(v >> 4) & 15], HEX[v & 15] };
        put(t, 4);
    }
}

static la_ssize_t __cdecl on_read(void *a, void *d, const void **block)
{
    DWORD n = 0;
    (void)a;
    (void)d;
    if (!ReadFile(g_in, g_inBuf, (DWORD)sizeof g_inBuf, &n, NULL))
        return -1;
    *block = g_inBuf;
    return (la_ssize_t)n;
}

static la_int64_t __cdecl on_seek(void *a, void *d, la_int64_t offset, int whence)
{
    LARGE_INTEGER o;
    LARGE_INTEGER r;
    (void)a;
    (void)d;
    if (whence < 0 || whence > 2)
        return -30;
    o.QuadPart = offset;
    if (!SetFilePointerEx(g_in, o, &r, (DWORD)whence))
        return -30;
    return r.QuadPart;
}

static struct {
    const char *(__cdecl *version_details)(void);
    void *(__cdecl *read_new)(void);
    int(__cdecl *set_options)(void *, const char *);
    int(__cdecl *set_seek_callback)(void *, seek_cb);
    int(__cdecl *read_open)(void *, void *, void *, read_cb, void *);
    int(__cdecl *next_header)(void *, void **);
    int(__cdecl *data_block)(void *, const void **, size_t *, la_int64_t *);
    int(__cdecl *data_skip)(void *);
    const char *(__cdecl *error_string)(void *);
    int(__cdecl *errno_)(void *);
    int(__cdecl *read_free)(void *);
} la;

static struct {
    const wchar_t *(__cdecl *pathname_w)(void *);
    const wchar_t *(__cdecl *symlink_w)(void *);
    const wchar_t *(__cdecl *hardlink_w)(void *);
    unsigned short(__cdecl *filetype)(void *); /* __LA_MODE_T is unsigned short on _WIN32 */
    la_int64_t(__cdecl *size)(void *);
    int(__cdecl *size_is_set)(void *);
    __int64(__cdecl *mtime)(void *);
    long(__cdecl *mtime_nsec)(void *);
    int(__cdecl *mtime_is_set)(void *);
    int(__cdecl *is_encrypted)(void *);
    int(__cdecl *sparse_count)(void *);
} entry;

typedef la_ssize_t(__cdecl *write_cb)(void *, void *, const void *, size_t);
typedef int(__cdecl *open_close_cb)(void *, void *);

/* T-F576: the writer, bound with the reader; none of it is called outside create and probe. */
static struct {
    void *(__cdecl *write_new)(void);
    int(__cdecl *set_options)(void *, const char *);
    int(__cdecl *bytes_in_last_block)(void *, int);
    int(__cdecl *write_open)(void *, void *, open_close_cb, write_cb, open_close_cb);
    int(__cdecl *write_header)(void *, void *);
    la_ssize_t(__cdecl *write_data)(void *, const void *, size_t);
    int(__cdecl *finish_entry)(void *);
    int(__cdecl *write_close)(void *);
    int(__cdecl *write_free)(void *);
    void *(__cdecl *entry_new)(void);
    void(__cdecl *entry_clear)(void *);
    void(__cdecl *entry_free)(void *);
    void(__cdecl *copy_pathname_w)(void *, const wchar_t *);
    void(__cdecl *set_filetype)(void *, unsigned int);
    void(__cdecl *set_perm)(void *, unsigned short);
    void(__cdecl *set_size)(void *, la_int64_t);
    void(__cdecl *set_mtime)(void *, __int64, long);
} w;

/* The formats and filters Pakko may name. Never support_*_all: that adds mtree, which reads
   local files, and filters that start an external program (DECISIONS, "T-F470"). */
#define KIND_FORMAT 0
#define KIND_FILTER 1

struct support {
    const char *name;
    const char *exportName;
    int kind;
    support_fn fn;
};

static struct support g_supports[] = {
    { "tar", "archive_read_support_format_tar", KIND_FORMAT, NULL },
    { "cpio", "archive_read_support_format_cpio", KIND_FORMAT, NULL },
    { "7zip", "archive_read_support_format_7zip", KIND_FORMAT, NULL },
    { "rar", "archive_read_support_format_rar", KIND_FORMAT, NULL },
    { "rar5", "archive_read_support_format_rar5", KIND_FORMAT, NULL },
    { "cab", "archive_read_support_format_cab", KIND_FORMAT, NULL },
    { "iso9660", "archive_read_support_format_iso9660", KIND_FORMAT, NULL },
    { "ar", "archive_read_support_format_ar", KIND_FORMAT, NULL },
    { "raw", "archive_read_support_format_raw", KIND_FORMAT, NULL },
    { "gzip", "archive_read_support_filter_gzip", KIND_FILTER, NULL },
    { "bzip2", "archive_read_support_filter_bzip2", KIND_FILTER, NULL },
    { "compress", "archive_read_support_filter_compress", KIND_FILTER, NULL },
    { "xz", "archive_read_support_filter_xz", KIND_FILTER, NULL },
    { "lzma", "archive_read_support_filter_lzma", KIND_FILTER, NULL },
    { "lzip", "archive_read_support_filter_lzip", KIND_FILTER, NULL },
    { "zstd", "archive_read_support_filter_zstd", KIND_FILTER, NULL },
};
#define SUPPORT_COUNT ((int)(sizeof g_supports / sizeof g_supports[0]))

/* T-F576: the formats and filters create may name, as tar.exe writes them today. */
static struct support g_writers[] = {
    { "pax_restricted", "archive_write_set_format_pax_restricted", KIND_FORMAT, NULL },
    { "7zip", "archive_write_set_format_7zip", KIND_FORMAT, NULL },
    { "raw", "archive_write_set_format_raw", KIND_FORMAT, NULL },
    { "gzip", "archive_write_add_filter_gzip", KIND_FILTER, NULL },
    { "bzip2", "archive_write_add_filter_bzip2", KIND_FILTER, NULL },
    { "xz", "archive_write_add_filter_xz", KIND_FILTER, NULL },
    { "lzma", "archive_write_add_filter_lzma", KIND_FILTER, NULL },
    { "zstd", "archive_write_add_filter_zstd", KIND_FILTER, NULL },
};
#define WRITER_COUNT ((int)(sizeof g_writers / sizeof g_writers[0]))

/* Whether every export the writer calls is bound; a DLL without them still reads. */
static int g_writerBound;

/* The core exports load() found missing, printed after the V line. */
static const char *g_missing[32];
static int g_missingCount;

static int load(void)
{
    int missing = 0;
    const HMODULE m = LoadLibraryExW(L"C:\\Windows\\System32\\archiveint.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (m == NULL)
        return EXIT_LOAD;
#define BIND(field, name)                                       \
    *(FARPROC *)&(field) = GetProcAddress(m, name);             \
    if ((field) == NULL) {                                      \
        if (g_missingCount < (int)(sizeof g_missing / sizeof g_missing[0])) \
            g_missing[g_missingCount++] = name;                 \
        missing = 1;                                            \
    }
    BIND(la.version_details, "archive_version_details")
    BIND(la.read_new, "archive_read_new")
    BIND(la.set_options, "archive_read_set_options")
    BIND(la.set_seek_callback, "archive_read_set_seek_callback")
    BIND(la.read_open, "archive_read_open")
    BIND(la.next_header, "archive_read_next_header")
    BIND(la.data_block, "archive_read_data_block")
    BIND(la.data_skip, "archive_read_data_skip")
    BIND(la.error_string, "archive_error_string")
    BIND(la.errno_, "archive_errno")
    BIND(la.read_free, "archive_read_free")
    BIND(entry.pathname_w, "archive_entry_pathname_w")
    BIND(entry.symlink_w, "archive_entry_symlink_w")
    BIND(entry.hardlink_w, "archive_entry_hardlink_w")
    BIND(entry.filetype, "archive_entry_filetype")
    BIND(entry.size, "archive_entry_size")
    BIND(entry.size_is_set, "archive_entry_size_is_set")
    BIND(entry.mtime, "archive_entry_mtime")
    BIND(entry.mtime_nsec, "archive_entry_mtime_nsec")
    BIND(entry.mtime_is_set, "archive_entry_mtime_is_set")
    BIND(entry.is_encrypted, "archive_entry_is_encrypted")
    BIND(entry.sparse_count, "archive_entry_sparse_count")
#undef BIND
    /* A build without one format or filter still serves the others: probe reports it as "-",
       and only a run that asks for it is refused. */
    for (int i = 0; i < SUPPORT_COUNT; i++)
        g_supports[i].fn = (support_fn)(void *)GetProcAddress(m, g_supports[i].exportName);
    for (int i = 0; i < WRITER_COUNT; i++)
        g_writers[i].fn = (support_fn)(void *)GetProcAddress(m, g_writers[i].exportName);
    g_writerBound = 1;
#define BIND_W(field, name)                                     \
    *(FARPROC *)&(field) = GetProcAddress(m, name);             \
    if ((field) == NULL)                                        \
        g_writerBound = 0;
    BIND_W(w.write_new, "archive_write_new")
    BIND_W(w.set_options, "archive_write_set_options")
    BIND_W(w.bytes_in_last_block, "archive_write_set_bytes_in_last_block")
    BIND_W(w.write_open, "archive_write_open")
    BIND_W(w.write_header, "archive_write_header")
    BIND_W(w.write_data, "archive_write_data")
    BIND_W(w.finish_entry, "archive_write_finish_entry")
    BIND_W(w.write_close, "archive_write_close")
    BIND_W(w.write_free, "archive_write_free")
    BIND_W(w.entry_new, "archive_entry_new")
    BIND_W(w.entry_clear, "archive_entry_clear")
    BIND_W(w.entry_free, "archive_entry_free")
    BIND_W(w.copy_pathname_w, "archive_entry_copy_pathname_w")
    BIND_W(w.set_filetype, "archive_entry_set_filetype")
    BIND_W(w.set_perm, "archive_entry_set_perm")
    BIND_W(w.set_size, "archive_entry_set_size")
    BIND_W(w.set_mtime, "archive_entry_set_mtime")
#undef BIND_W
    return missing ? EXIT_EXPORT : EXIT_DONE;
}

static int report_failure(void *ar, __int64 code)
{
    put_str("F ");
    put_i64(code);
    put_str(" ");
    put_hex8(ar != NULL ? la.error_string(ar) : NULL);
    put_str("\n");
    return EXIT_ARCHIVE;
}

static int report_own_failure(__int64 code)
{
    put_str("F ");
    put_i64(code);
    put_str(" .\n");
    return EXIT_ARCHIVE;
}

/* The selection: ASCII decimal indices, one per line ending in '\n', strictly increasing, no
   leading zeros. Anything else refuses the run. */
static int parse_selection(const unsigned char *text, DWORD length, unsigned __int64 *indices, DWORD capacity, DWORD *count)
{
    DWORD n = 0;
    unsigned __int64 current = 0;
    int digits = 0;
    for (DWORD i = 0; i < length; i++) {
        const unsigned char c = text[i];
        if (c >= '0' && c <= '9') {
            if (digits >= 18 || (digits >= 1 && current == 0))
                return 0;
            current = current * 10 + (unsigned)(c - '0');
            digits++;
        } else if (c != '\n' || digits == 0 || n >= capacity || n >= MAX_SELECTED) {
            return 0;
        } else if (n > 0 && current <= indices[n - 1]) {
            return 0;
        } else {
            indices[n++] = current;
            current = 0;
            digits = 0;
        }
    }
    if (digits != 0 || n == 0)
        return 0;
    *count = n;
    return 1;
}

static int read_selection(const char *path, unsigned __int64 **selected, DWORD *count)
{
    int result = EXIT_SELECTION;
    unsigned char *text = NULL;
    unsigned __int64 *indices = NULL;
    DWORD got = 0;
    LARGE_INTEGER size;
    const HANDLE h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
                                 FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (h == INVALID_HANDLE_VALUE)
        return EXIT_SELECTION;
    if (GetFileSizeEx(h, &size) && size.QuadPart > 0 && size.QuadPart <= (LONGLONG)MAX_SELECTION_BYTES)
        text = (unsigned char *)HeapAlloc(GetProcessHeap(), 0, (SIZE_T)size.QuadPart);
    if (text != NULL && ReadFile(h, text, (DWORD)size.QuadPart, &got, NULL) && got == (DWORD)size.QuadPart)
        indices = (unsigned __int64 *)HeapAlloc(GetProcessHeap(), 0, ((SIZE_T)got / 2 + 1) * sizeof *indices);
    if (indices != NULL && parse_selection(text, got, indices, got / 2 + 1, count)) {
        *selected = indices;
        indices = NULL;
        result = EXIT_DONE;
    }
    if (indices != NULL)
        HeapFree(GetProcessHeap(), 0, indices);
    if (text != NULL)
        HeapFree(GetProcessHeap(), 0, text);
    CloseHandle(h);
    return result;
}

static void put_entry(unsigned __int64 index, void *e)
{
    const int encrypted = entry.is_encrypted(e);
    const int hasTime = entry.mtime_is_set(e);
    const wchar_t *link = entry.symlink_w(e);
    if (link == NULL)
        link = entry.hardlink_w(e);
    put_str("E ");
    put_u64(index);
    put_str(" ");
    put_u64(entry.filetype(e));
    put_str(" ");
    if (entry.size_is_set(e))
        put_i64(entry.size(e));
    else
        put("-", 1);
    put_str(" ");
    if (hasTime)
        put_i64(entry.mtime(e));
    else
        put("-", 1);
    put_str(" ");
    put_i64(hasTime ? entry.mtime_nsec(e) : 0);
    put_str(" ");
    if (encrypted < 0)
        put("-", 1);
    else
        put_u64((unsigned)encrypted);
    put_str(" ");
    put_i64(entry.sparse_count(e));
    put_str(" ");
    put_hex16(entry.pathname_w(e));
    put_str(" ");
    put_hex16(link);
    put_str("\n");
}

static int is_plain_file(void *e)
{
    return entry.filetype(e) == AE_IFREG && entry.symlink_w(e) == NULL && entry.hardlink_w(e) == NULL;
}

/* FILETIME counts 100 ns from 1601 and SetFileTime takes it below 2^63: anything outside is not
   representable, and the file keeps the time it was written at. */
#define UNIX_TO_1601 11644473600LL
#define MAX_FILETIME_SECONDS (0x7FFFFFFFFFFFFFFFLL / 10000000LL - UNIX_TO_1601 - 1)

static int to_filetime(__int64 seconds, long nanoseconds, FILETIME *ft)
{
    ULARGE_INTEGER u;
    if (seconds < -UNIX_TO_1601 || seconds > MAX_FILETIME_SECONDS || nanoseconds < 0 || nanoseconds >= 1000000000L)
        return 0;
    u.QuadPart = (unsigned __int64)(seconds + UNIX_TO_1601) * 10000000ULL + (unsigned __int64)nanoseconds / 100;
    ft->dwLowDateTime = u.LowPart;
    ft->dwHighDateTime = u.HighPart;
    return 1;
}

static int open_output(unsigned __int64 index, HANDLE *file)
{
    wchar_t path[32] = L"out\\";
    wchar_t digits[24];
    int i = 24;
    int k = 4;
    do {
        digits[--i] = (wchar_t)(L'0' + (int)(index % 10));
        index /= 10;
    } while (index != 0 && i > 0);
    while (i < 24 && k < 31)
        path[k++] = digits[i++];
    path[k] = 0;
    *file = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    return *file == INVALID_HANDLE_VALUE ? EXIT_WRITE : EXIT_DONE;
}

static int write_at(HANDLE file, la_int64_t offset, const void *block, size_t length)
{
    LARGE_INTEGER position;
    const unsigned char *p = (const unsigned char *)block;
    position.QuadPart = offset;
    if (!SetFilePointerEx(file, position, NULL, FILE_BEGIN))
        return EXIT_WRITE;
    while (length > 0) {
        const DWORD chunk = length > 0x40000000u ? 0x40000000u : (DWORD)length;
        DWORD n = 0;
        if (!WriteFile(file, p, chunk, &n, NULL) || n == 0)
            return EXIT_WRITE;
        p += n;
        length -= n;
    }
    return EXIT_DONE;
}

/* Sets out\<index>'s length to the entry's end and its time to the entry's, when FILETIME holds it. */
static int finish_output(HANDLE file, void *e, unsigned __int64 end)
{
    LARGE_INTEGER position;
    FILETIME ft;
    position.QuadPart = (LONGLONG)end;
    if (!SetFilePointerEx(file, position, NULL, FILE_BEGIN) || !SetEndOfFile(file))
        return EXIT_WRITE;
    if (entry.mtime_is_set(e) && to_filetime(entry.mtime(e), entry.mtime_nsec(e), &ft) && !SetFileTime(file, NULL, NULL, &ft))
        return EXIT_WRITE;
    return EXIT_DONE;
}

/* T-F479: in a test (testIndex set), a "P" line, written through, each time the entry's end grew by
   PROGRESS_STEP. Extract's bar is Pakko's poll of out\; only a test has no file to poll. */
static void report_progress(const unsigned __int64 *testIndex, unsigned __int64 end, unsigned __int64 *reported)
{
    if (testIndex == NULL || end - *reported < PROGRESS_STEP)
        return;
    put_str("P ");
    put_u64(*testIndex);
    put_str(" ");
    put_u64(end);
    put_str("\n");
    flush_out();
    *reported = end;
}

/* Reads one entry's data; writes it to out\<index> when file is not INVALID_HANDLE_VALUE. The
   total is charged with the entry's logical end, not its data bytes: a hole costs the disk what data
   does (NTFS zero-fills up to the end), so a sparse entry claiming terabytes is stopped before the
   write that would reach them. */
static int copy_entry(void *ar, void *e, const unsigned __int64 *testIndex, HANDLE file, unsigned __int64 *total, unsigned __int64 maxTotal, unsigned __int64 *bytes)
{
    const la_int64_t declared = entry.size_is_set(e) ? entry.size(e) : -1;
    const unsigned __int64 room = maxTotal >= *total ? maxTotal - *total : 0;
    unsigned __int64 end = 0;
    unsigned __int64 reported = 0;
    *bytes = 0;
    for (;;) {
        const void *block = NULL;
        size_t length = 0;
        la_int64_t offset = 0;
        const int r = la.data_block(ar, &block, &length, &offset);
        if (r == ARCHIVE_EOF)
            break;
        /* A warning on the data is the entry's damage (a 7z or RAR CRC mismatch): a failure. */
        if (r != ARCHIVE_OK)
            return report_failure(ar, r);
        if (offset < 0 || (unsigned __int64)offset + length < (unsigned __int64)offset)
            return report_own_failure(FAIL_OFFSET);
        if ((unsigned __int64)offset + length > end)
            end = (unsigned __int64)offset + length;
        if (declared >= 0 && end > (unsigned __int64)declared)
            return report_own_failure(FAIL_OVERRUN);
        if (end > room)
            return report_own_failure(FAIL_TOTAL);
        if (file != INVALID_HANDLE_VALUE && length > 0 && write_at(file, offset, block, length) != EXIT_DONE)
            return EXIT_WRITE;
        report_progress(testIndex, end, &reported);
    }
    /* Only a sparse entry ends in a hole; a plain one keeps the length its data gave, which Pakko
       compares with the listed size. */
    if (entry.sparse_count(e) > 0 && declared >= 0 && end < (unsigned __int64)declared)
        end = (unsigned __int64)declared;
    if (end > room)
        return report_own_failure(FAIL_TOTAL);
    *total += end;
    *bytes = end;
    return file != INVALID_HANDLE_VALUE ? finish_output(file, e, end) : EXIT_DONE;
}

static int extract_one(void *ar, void *e, unsigned __int64 index, int write, int test, unsigned __int64 *total, unsigned __int64 maxTotal)
{
    HANDLE file = INVALID_HANDLE_VALUE;
    unsigned __int64 bytes = 0;
    int r;
    if (!is_plain_file(e))
        return report_own_failure(FAIL_NOT_REGULAR);
    if (write && open_output(index, &file) != EXIT_DONE)
        return EXIT_WRITE;
    r = copy_entry(ar, e, test ? &index : NULL, file, total, maxTotal, &bytes);
    if (file != INVALID_HANDLE_VALUE && !CloseHandle(file) && r == EXIT_DONE)
        r = EXIT_WRITE;
    if (r == EXIT_DONE) {
        put_str("K ");
        put_u64(index);
        put_str(" ");
        put_u64(bytes);
        put_str("\n");
        /* T-F479: a test's percents come from these lines; buffered, they all arrived at exit. */
        if (test)
            flush_out();
    }
    return r;
}

static int parse_u64(const char *s, unsigned __int64 *value)
{
    unsigned __int64 x = 0;
    int n = 0;
    for (; *s != 0; s++, n++) {
        if (*s < '0' || *s > '9' || n >= 19)
            return 0;
        x = x * 10 + (unsigned)(*s - '0');
    }
    *value = x;
    return n > 0;
}

/* The g_supports index of the len-character name of this kind, or -1. */
static int find_support(const char *name, int len, int kind)
{
    for (int i = 0; i < SUPPORT_COUNT; i++) {
        const char *known = g_supports[i].name;
        int k = 0;
        while (k < len && known[k] == name[k])
            k++;
        if (g_supports[i].kind == kind && k == len && known[len] == 0)
            return i;
    }
    return -1;
}

/* Marks each comma-separated name of list in wanted; an empty list, a name of the other kind, an
   unknown or a repeated name is a usage error. */
static int parse_supports(const char *list, int kind, int *wanted)
{
    if (*list == 0)
        return 0;
    while (*list != 0) {
        int len = 0;
        while (list[len] != 0 && list[len] != ',')
            len++;
        const int i = len > 0 ? find_support(list, len, kind) : -1;
        if (i < 0 || wanted[i])
            return 0;
        wanted[i] = 1;
        list += len;
        if (*list == ',') {
            list++;
            if (*list == 0)
                return 0;
        }
    }
    return 1;
}

static int valid_charset(const char *s)
{
    int n = 0;
    for (; *s != 0; s++, n++) {
        const char c = *s;
        if (n >= 16 || !((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || c == '-'))
            return 0;
    }
    return n > 0;
}

static int probe(void)
{
    for (int i = 0; i < SUPPORT_COUNT; i++) {
        void *ar = la.read_new();
        if (ar == NULL)
            return report_own_failure(FAIL_NO_READER);
        put_str("C ");
        put_str(g_supports[i].name);
        put_str(" ");
        if (g_supports[i].fn == NULL)
            put("-", 1);
        else
            put_i64(g_supports[i].fn(ar));
        put_str("\n");
        la.read_free(ar);
    }
    /* T-F576: each writer format and filter on a fresh writer; "-" when the DLL lacks it or any
       export the writer calls. */
    for (int i = 0; i < WRITER_COUNT; i++) {
        void *ar = g_writerBound ? w.write_new() : NULL;
        put_str("C w-");
        put_str(g_writers[i].name);
        put_str(" ");
        if (ar == NULL || g_writers[i].fn == NULL)
            put("-", 1);
        else
            put_i64(g_writers[i].fn(ar));
        put_str("\n");
        if (ar != NULL)
            w.write_free(ar);
    }
    return EXIT_DONE;
}

/* ---- T-F576: create. The archive goes to the handle Pakko gave as stderr (a file it opened);
   stdin carries the entries as frames (docs/ARCHITECTURE.md, "Archive helper"). ---- */

static HANDLE g_archive;
static wchar_t g_name[MAX_NAME_UNITS + 1];

static la_ssize_t __cdecl on_write(void *a, void *d, const void *buffer, size_t length)
{
    const unsigned char *p = (const unsigned char *)buffer;
    size_t left = length;
    (void)a;
    (void)d;
    while (left > 0) {
        const DWORD chunk = left > 0x40000000u ? 0x40000000u : (DWORD)left;
        DWORD n = 0;
        if (!WriteFile(g_archive, p, chunk, &n, NULL) || n == 0)
            return -1;
        p += n;
        left -= n;
    }
    return (la_ssize_t)length;
}

/* 1 when exactly n bytes came from stdin. */
static int read_exact(void *buffer, DWORD n)
{
    unsigned char *p = (unsigned char *)buffer;
    while (n > 0) {
        DWORD got = 0;
        if (!ReadFile(g_in, p, n, &got, NULL) || got == 0)
            return 0;
        p += got;
        n -= got;
    }
    return 1;
}

static int find_writer(const char *name, int kind)
{
    for (int i = 0; i < WRITER_COUNT; i++) {
        if (g_writers[i].kind == kind && lstrcmpA(g_writers[i].name, name) == 0)
            return i;
    }
    return -1;
}

static int valid_options(const char *s)
{
    int n = 0;
    for (; *s != 0; s++, n++) {
        const char c = *s;
        if (n >= 256 || !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || c == ':' || c == '=' || c == ',' || c == '!' || c == '-' || c == '_'))
            return 0;
    }
    return n > 0;
}

/* One frame after its kind byte: the entry's header goes to the writer, then a file's bytes. */
/* Reads a frame's name into g_name, its time and, for a file, its size; EXIT_DONE, or the failure reported. */
static int read_frame_head(unsigned char kind, __int64 *seconds, unsigned int *nanoseconds, unsigned __int64 *size)
{
    unsigned int units = 0;
    if (!read_exact(&units, sizeof units))
        return report_own_failure(FAIL_SHORT_INPUT);
    if (units == 0 || units > MAX_NAME_UNITS)
        return report_own_failure(FAIL_FRAME);
    if (!read_exact(g_name, units * (DWORD)sizeof(wchar_t)) || !read_exact(seconds, sizeof *seconds)
        || !read_exact(nanoseconds, sizeof *nanoseconds))
        return report_own_failure(FAIL_SHORT_INPUT);
    g_name[units] = 0;
    for (unsigned int i = 0; i < units; i++) {
        if (g_name[i] == 0)
            return report_own_failure(FAIL_FRAME);
    }
    if (*nanoseconds >= 1000000000u)
        return report_own_failure(FAIL_FRAME);
    if (kind != FRAME_FILE)
        return EXIT_DONE;
    if (!read_exact(size, sizeof *size))
        return report_own_failure(FAIL_SHORT_INPUT);
    return *size > 0x7FFFFFFFFFFFFFFFULL ? report_own_failure(FAIL_FRAME) : EXIT_DONE;
}

/* Copies exactly size bytes of stdin into the entry whose header was just written. */
static int copy_entry_data(void *ar, unsigned __int64 size)
{
    while (size > 0) {
        const DWORD chunk = size < sizeof g_inBuf ? (DWORD)size : (DWORD)sizeof g_inBuf;
        la_ssize_t n;
        if (!read_exact(g_inBuf, chunk))
            return report_own_failure(FAIL_SHORT_INPUT);
        n = w.write_data(ar, g_inBuf, chunk);
        if (n < 0)
            return report_failure(ar, n);
        if ((unsigned __int64)n != chunk)
            return report_own_failure(FAIL_SHORT_WRITE);
        size -= chunk;
    }
    return EXIT_DONE;
}

/* T-F616: the chunks of an S frame, up to its 0 length; a chunk longer than the buffer is no frame Pakko sends. */
static int copy_stream_chunks(void *ar)
{
    for (;;) {
        unsigned int length = 0;
        la_ssize_t n;
        if (!read_exact(&length, sizeof length))
            return report_own_failure(FAIL_SHORT_INPUT);
        if (length == 0)
            return EXIT_DONE;
        if (length > sizeof g_inBuf)
            return report_own_failure(FAIL_FRAME);
        if (!read_exact(g_inBuf, length))
            return report_own_failure(FAIL_SHORT_INPUT);
        n = w.write_data(ar, g_inBuf, length);
        if (n < 0)
            return report_failure(ar, n);
        if ((unsigned __int64)n != length)
            return report_own_failure(FAIL_SHORT_WRITE);
    }
}

static int write_stream_frame(void *ar, void *e)
{
    __int64 seconds = 0;
    unsigned int nanoseconds = 0;
    int r = read_frame_head(FRAME_STREAM, &seconds, &nanoseconds, NULL);
    if (r != EXIT_DONE)
        return r;

    w.entry_clear(e);
    w.copy_pathname_w(e, g_name);
    w.set_mtime(e, seconds, (long)nanoseconds);
    w.set_filetype(e, AE_IFREG);
    w.set_perm(e, (unsigned short)0666);
    r = w.write_header(ar, e);
    if (r != ARCHIVE_OK)
        return report_failure(ar, r);
    r = copy_stream_chunks(ar);
    if (r != EXIT_DONE)
        return r;
    r = w.finish_entry(ar);
    return r == ARCHIVE_OK ? EXIT_DONE : report_failure(ar, r);
}

static int write_frame(void *ar, void *e, unsigned char kind)
{
    __int64 seconds = 0;
    unsigned int nanoseconds = 0;
    unsigned __int64 size = 0;
    int r = read_frame_head(kind, &seconds, &nanoseconds, &size);
    if (r != EXIT_DONE)
        return r;

    w.entry_clear(e);
    w.copy_pathname_w(e, g_name);
    w.set_mtime(e, seconds, (long)nanoseconds);
    /* As tar.exe stores a Windows file: 0666 for a file, 0777 for a folder, owner 0 (measured). */
    w.set_filetype(e, kind == FRAME_FILE ? AE_IFREG : AE_IFDIR);
    w.set_perm(e, (unsigned short)(kind == FRAME_FILE ? 0666 : 0777));
    w.set_size(e, (la_int64_t)size);
    r = w.write_header(ar, e);
    if (r != ARCHIVE_OK)
        return report_failure(ar, r);
    r = copy_entry_data(ar, size);
    if (r != EXIT_DONE)
        return r;
    r = w.finish_entry(ar);
    return r == ARCHIVE_OK ? EXIT_DONE : report_failure(ar, r);
}

/* T-F576 batch 4b: libarchive 3.5's writers need a narrow name (archive_entry_pathname) made under the
   C runtime's LC_CTYPE; in the "C" locale every character past U+00FF fails it, and the entry is
   refused "without pathname" (measured on PakkoW10, 3.5.2). archiveint.dll calls ucrtbase's _o_
   exports, whose locale is apart from the one setlocale sets (measured: setlocale gave ".utf8",
   _o_setlocale still "C"), so it is set there, to UTF-8, which loses no name. 3.8 asks the wide name
   and needs none of it. ucrtbase.dll is already loaded with the DLL; nothing is loaded here. Without
   the export, or if it refuses, the locale stays "C" and the gate's round trip keeps creation on
   tar.exe. */
static const char *set_names_locale(const char *locale)
{
    typedef char *(__cdecl *setlocale_fn)(int, const char *);
    const HMODULE crt = GetModuleHandleW(L"ucrtbase.dll");
    const setlocale_fn set = crt != NULL ? (setlocale_fn)(void *)GetProcAddress(crt, "_o_setlocale") : NULL;
    return set != NULL ? set(LC_CTYPE, locale) : NULL;
}

static void use_utf8_names(void)
{
    (void)set_names_locale(".UTF8"); /* checked by the round trip, not here: see above */
}

/* Writes every frame up to the end frame; EXIT_DONE only when nothing follows it. An S frame
   (T-F616) is raw's only frame: first, alone, and the end frame right after it. */
static int write_entries(void *ar, void *e, int raw)
{
    int frames = 0;
    int streamed = 0;
    for (;; frames++) {
        unsigned char kind = 0;
        int r;
        if (!read_exact(&kind, 1))
            return report_own_failure(FAIL_SHORT_INPUT);
        if (kind == FRAME_END)
            /* Nothing may follow the end: a feed Pakko cut short is never taken as whole. */
            return read_exact(&kind, 1) ? report_own_failure(FAIL_FRAME) : EXIT_DONE;
        if (streamed)
            return report_own_failure(FAIL_FRAME);
        if (kind == FRAME_STREAM) {
            if (!raw || frames > 0)
                return report_own_failure(FAIL_FRAME);
            streamed = 1;
            r = write_stream_frame(ar, e);
        } else if (kind == FRAME_FILE || kind == FRAME_DIR) {
            r = write_frame(ar, e, kind);
        } else {
            return report_own_failure(FAIL_FRAME);
        }
        if (r != EXIT_DONE)
            return r;
    }
}

static int create(void *ar, int format, int filter, const char *options)
{
    void *e;
    int r = EXIT_DONE;
    if (g_writers[format].fn(ar) != ARCHIVE_OK || (filter >= 0 && g_writers[filter].fn(ar) != ARCHIVE_OK)) {
        put_str("F 0 .\n");
        return EXIT_CAPABILITY;
    }
    if (options != NULL && w.set_options(ar, options) != ARCHIVE_OK)
        return report_failure(ar, FAIL_OPTION);
    /* As tar.exe writing a file: no padding to a 10240-byte block (measured: a 4096-byte tar). */
    if (w.bytes_in_last_block(ar, 1) != ARCHIVE_OK)
        return report_failure(ar, FAIL_OPTION);
    use_utf8_names();
    r = w.write_open(ar, NULL, NULL, on_write, NULL);
    if (r != ARCHIVE_OK)
        return report_failure(ar, r);
    e = w.entry_new();
    if (e == NULL)
        return report_own_failure(FAIL_NO_WRITER);
    r = write_entries(ar, e, lstrcmpA(g_writers[format].name, "raw") == 0);
    w.entry_free(e);
    if (r != EXIT_DONE)
        return r;
    r = w.write_close(ar);
    return r == ARCHIVE_OK ? EXIT_DONE : report_failure(ar, r);
}

/* T-F576 stage C: raw's one entry is read whole in a list too, so Pakko learns its length (raw has
   none) and a damaged stream fails the list; the total bounds what it decompresses to. */
static int count_entry(void *ar, void *e, unsigned __int64 index, unsigned __int64 *total, unsigned __int64 maxTotal)
{
    unsigned __int64 bytes = 0;
    const int r = copy_entry(ar, e, NULL, INVALID_HANDLE_VALUE, total, maxTotal, &bytes);
    if (r != EXIT_DONE)
        return r;
    put_str("K ");
    put_u64(index);
    put_str(" ");
    put_u64(bytes);
    put_str("\n");
    return EXIT_DONE;
}

static int open_archive(void *ar, int raw)
{
    const int r = la.read_open(ar, NULL, NULL, on_read, NULL);
    if (r == ARCHIVE_OK)
        return EXIT_DONE;
    /* With libarchive's own words, which Pakko reports as before. */
    if (!raw && la.errno_(ar) == ARCHIVE_ERRNO_FILE_FORMAT)
        return report_failure(ar, FAIL_UNRECOGNIZED);
    return report_failure(ar, r);
}

/* "W" for a header libarchive read with a warning; nothing for one it read cleanly. */
static void report_warning(void *ar, int r, unsigned __int64 index)
{
    if (r != ARCHIVE_WARN)
        return;
    put_str("W ");
    put_u64(index);
    put_str(" ");
    put_i64(la.errno_(ar));
    put_str(" ");
    put_hex8(la.error_string(ar));
    put_str("\n");
}

static int run(void *ar, int extract, int test, int raw, const unsigned __int64 *selected, DWORD selectedCount, unsigned __int64 maxTotal)
{
    unsigned __int64 total = 0;
    DWORD next = 0;
    int r = open_archive(ar, raw);
    if (r != EXIT_DONE)
        return r;
    for (unsigned __int64 index = 0;; index++) {
        void *e = NULL;
        r = la.next_header(ar, &e);
        if (r == ARCHIVE_EOF)
            break;
        if (r != ARCHIVE_OK && r != ARCHIVE_WARN)
            return report_failure(ar, r);
        report_warning(ar, r, index);
        put_entry(index, e);
        if ((extract || test) && next < selectedCount && selected[next] == index) {
            next++;
            r = extract_one(ar, e, index, extract, test, &total, maxTotal);
            if (r != EXIT_DONE)
                return r;
        } else if (raw) {
            r = count_entry(ar, e, index, &total, maxTotal);
            if (r != EXIT_DONE)
                return r;
        } else {
            r = la.data_skip(ar);
            if (r != ARCHIVE_OK && r != ARCHIVE_WARN)
                return report_failure(ar, r);
        }
    }
    if (next != selectedCount) {
        report_own_failure(FAIL_SELECTION_LEFT);
        return EXIT_SELECTION;
    }
    return EXIT_DONE;
}

struct args {
    const char *mode;
    const char *charset;
    const char *locale;
    const char *selectPath;
    const char *formats;
    const char *filters;
    const char *maxTotal;
    const char *options;
    int probe;
    int create;
    int writeFormat;
    int writeFilter;
    int extract;
    int test;
    int head;
    int decompress;
    int raw;
    int wanted[SUPPORT_COUNT];
};

/* Takes a switch's value; a switch given twice is a usage error. */
static int take(const char **slot, const char *value)
{
    if (*slot != NULL)
        return 0;
    *slot = value;
    return 1;
}

/* Where a switch's value goes; NULL for a switch the helper does not take. */
static const char **slot_for(struct args *a, const char *name)
{
    if (lstrcmpA(name, "--hdrcharset") == 0)
        return &a->charset;
    if (lstrcmpA(name, "--locale") == 0)
        return &a->locale;
    if (lstrcmpA(name, "--select") == 0)
        return &a->selectPath;
    if (lstrcmpA(name, "--format") == 0)
        return &a->formats;
    if (lstrcmpA(name, "--filter") == 0)
        return &a->filters;
    if (lstrcmpA(name, "--max-total") == 0)
        return &a->maxTotal;
    if (lstrcmpA(name, "--options") == 0)
        return &a->options;
    return NULL;
}

/* T-F576: create takes one writer format, at most one filter, and no reader switch. */
static int create_args_ok(struct args *a)
{
    a->writeFormat = a->formats != NULL ? find_writer(a->formats, KIND_FORMAT) : -1;
    a->writeFilter = a->filters != NULL ? find_writer(a->filters, KIND_FILTER) : -1;
    return a->writeFormat >= 0 && (a->filters == NULL || a->writeFilter >= 0)
        && (a->options == NULL || valid_options(a->options))
        && a->charset == NULL && a->locale == NULL && a->selectPath == NULL && a->maxTotal == NULL;
}

static int wanted_count(const struct args *a, int kind)
{
    int n = 0;
    for (int i = 0; i < SUPPORT_COUNT; i++)
        n += a->wanted[i] && g_supports[i].kind == kind;
    return n;
}

static int wanted_named(const struct args *a, const char *name)
{
    const int i = find_support(name, lstrlenA(name), KIND_FORMAT);
    return i >= 0 && a->wanted[i];
}

/* T-F576 stage C: raw reads anything as one file, so it runs alone, through exactly one filter; and
   --locale only for the formats whose names have no charset of their own (ISO 9660 and ar). */
static int stage_c_args_ok(const struct args *a)
{
    const int formats = wanted_count(a, KIND_FORMAT);
    if (a->raw && (formats != 1 || wanted_count(a, KIND_FILTER) != 1 || a->charset != NULL))
        return 0;
    if (a->head && !a->raw)
        return 0;
    const int localeFormats = wanted_named(a, "iso9660") + wanted_named(a, "ar");
    /* Under the "C" locale their names come back as Latin-1 without an error: a locale is required. */
    if (a->locale == NULL)
        return localeFormats == 0;
    if (a->charset != NULL || formats != localeFormats)
        return 0;
    return lstrcmpA(a->locale, "utf8") == 0 || lstrcmpA(a->locale, "acp") == 0;
}

/* list, extract and test: the reader's formats and filters, a selection exactly when entries are read,
   a size cap exactly when they are written out, and no writer options. */
static int reader_args_ok(struct args *a)
{
    if (a->options != NULL)
        return 0;
    a->extract = lstrcmpA(a->mode, "extract") == 0;
    a->test = lstrcmpA(a->mode, "test") == 0;
    a->head = lstrcmpA(a->mode, "head") == 0;
    a->decompress = lstrcmpA(a->mode, "decompress") == 0;
    const int extract = a->extract;
    const int test = a->test;
    if (lstrcmpA(a->mode, "list") != 0 && !extract && !test && !a->head && !a->decompress)
        return 0;
    if (a->formats == NULL || !parse_supports(a->formats, KIND_FORMAT, a->wanted))
        return 0;
    if (a->filters != NULL && !parse_supports(a->filters, KIND_FILTER, a->wanted))
        return 0;
    a->raw = wanted_named(a, "raw");
    /* T-F622: decompress writes raw's one stream; no container is read there. */
    if (a->decompress && !a->raw)
        return 0;
    /* raw is bounded in every mode but head, which stops at HEAD_BYTES itself. */
    const int bounded = extract || (a->raw && !a->head);
    if ((extract || test) != (a->selectPath != NULL) || bounded != (a->maxTotal != NULL))
        return 0;
    if (!stage_c_args_ok(a))
        return 0;
    return a->charset == NULL || valid_charset(a->charset);
}

/* Fills a from argv; 0 when the command line is not one docs/ARCHITECTURE.md allows. */
static int parse_args(int argc, char **argv, struct args *a)
{
    if (argc < 2 || (argc - 2) % 2 != 0)
        return 0;
    a->mode = argv[1];
    for (int i = 2; i + 1 < argc; i += 2) {
        const char **slot = slot_for(a, argv[i]);
        if (slot == NULL || !take(slot, argv[i + 1]))
            return 0;
    }
    a->probe = lstrcmpA(a->mode, "probe") == 0;
    if (a->probe)
        return argc == 2;
    a->create = lstrcmpA(a->mode, "create") == 0;
    return a->create ? create_args_ok(a) : reader_args_ok(a);
}

/* Enables the requested formats and filters and the header charset on ar. */
static int prepare_reader(void *ar, const struct args *a)
{
    for (int i = 0; i < SUPPORT_COUNT; i++) {
        if (a->wanted[i] && (g_supports[i].fn == NULL || g_supports[i].fn(ar) != ARCHIVE_OK)) {
            put_str("F 0 .\n");
            return EXIT_CAPABILITY;
        }
    }
    if (a->charset != NULL) {
        char option[32] = "hdrcharset=";
        int k = lstrlenA(option);
        int c = 0;
        while (a->charset[c] != 0 && k < (int)sizeof option - 1)
            option[k++] = a->charset[c++];
        option[k] = 0;
        if (a->charset[c] != 0)
            return EXIT_USAGE;
        if (la.set_options(ar, option) != ARCHIVE_OK)
            return report_failure(ar, FAIL_OPTION);
    }
    /* Never left at "C" when asked: there a name past ASCII comes out as Latin-1, silently. */
    if (a->locale != NULL && set_names_locale(lstrcmpA(a->locale, "utf8") == 0 ? ".UTF8" : ".ACP") == NULL)
        return report_own_failure(FAIL_LOCALE);
    const int r = la.set_seek_callback(ar, on_seek);
    return r == ARCHIVE_OK ? EXIT_DONE : report_failure(ar, r);
}

static void put_version(void)
{
    put_str("V ");
    put_hex8(la.version_details != NULL ? la.version_details() : NULL);
    put_str("\n");
    for (int i = 0; i < g_missingCount; i++) {
        put_str("X ");
        put_str(g_missing[i]);
        put_str("\n");
    }
}

static int run_probe(void)
{
    const int result = probe();
    if (result == EXIT_DONE)
        put_str("D\n");
    return result;
}

/* *ar is the writer, freed by main. */
static int run_create(const struct args *a, void **ar)
{
    int result;
    *ar = g_writerBound ? w.write_new() : NULL;
    if (*ar == NULL)
        return report_own_failure(FAIL_NO_WRITER);
    result = create(*ar, a->writeFormat, a->writeFilter, a->options);
    if (result == EXIT_DONE)
        put_str("D\n");
    return result;
}

static unsigned char g_head[HEAD_BYTES];

static void put_hex_bytes(const unsigned char *p, DWORD n)
{
    if (n == 0) { put(".", 1); return; }
    for (DWORD i = 0; i < n; i++) {
        const char t[2] = { HEX[p[i] >> 4], HEX[p[i] & 15] };
        put(t, 2);
    }
}

/* Up to HEAD_BYTES of the entry into g_head. Returns ARCHIVE_EOF when the stream ended, ARCHIVE_OK when
   it stopped at HEAD_BYTES or at a block out of order (raw's blocks come in order: one that does not
   start where the last ended ends the head), and libarchive's failure at damage. */
static int read_head(void *ar, DWORD *got)
{
    int r = ARCHIVE_OK;
    while (*got < HEAD_BYTES) {
        const void *block = NULL;
        size_t length = 0;
        la_int64_t offset = 0;
        r = la.data_block(ar, &block, &length, &offset);
        if (r != ARCHIVE_OK)
            return r;
        if (offset < 0 || (unsigned __int64)offset != *got)
            return ARCHIVE_OK;
        const DWORD take = length < (size_t)(HEAD_BYTES - *got) ? (DWORD)length : HEAD_BYTES - *got;
        CopyMemory(g_head + *got, block, take);
        *got += take;
    }
    return r;
}

/* T-F576 stage C: "H", the first HEAD_BYTES the stream decompresses to (fewer when it is shorter, or
   damaged further on: what came before the damage counts, as BareGzip reads a gzip's start), and 1 when
   the stream ended within them, 0 when it goes on or stopped at damage. */
static int run_head(void *ar)
{
    void *e = NULL;
    DWORD got = 0;
    int r = open_archive(ar, 1);
    if (r != EXIT_DONE)
        return r;
    r = la.next_header(ar, &e);
    if (r != ARCHIVE_EOF && r != ARCHIVE_OK && r != ARCHIVE_WARN)
        return report_failure(ar, r);
    if (r != ARCHIVE_EOF)
        r = read_head(ar, &got);
    if (r != ARCHIVE_OK && r != ARCHIVE_EOF && got == 0)
        return report_failure(ar, r);
    const int ended = r == ARCHIVE_EOF;
    put_str("H ");
    put_hex_bytes(g_head, got);
    put_str(ended ? " 1\n" : " 0\n");
    return EXIT_DONE;
}

/* T-F622: raw's one stream written whole, in order, into the pipe Pakko gives as stderr, where .NET's tar
   reader reads the tar inside it: the codec runs here, in the sandbox, and only its output leaves. The
   bytes are bounded by maxTotal, and "K" says how many were written, which Pakko compares with what it
   read; Pakko trusts the stream only after "D" and exit 0. */
static int run_decompress(void *ar, unsigned __int64 maxTotal)
{
    void *e = NULL;
    unsigned __int64 written = 0;
    int r = open_archive(ar, 1);
    if (r != EXIT_DONE)
        return r;
    r = la.next_header(ar, &e);
    if (r != ARCHIVE_OK && r != ARCHIVE_WARN)
        return report_failure(ar, r);
    report_warning(ar, r, 0);
    put_entry(0, e);
    for (;;) {
        const void *block = NULL;
        size_t length = 0;
        la_int64_t offset = 0;
        r = la.data_block(ar, &block, &length, &offset);
        if (r == ARCHIVE_EOF)
            break;
        /* A warning on the data is damage, as in copy_entry. */
        if (r != ARCHIVE_OK)
            return report_failure(ar, r);
        if (offset < 0 || (unsigned __int64)offset != written)
            return report_own_failure(FAIL_OFFSET);
        /* written never passes maxTotal, so the room left cannot wrap. */
        if (length > maxTotal - written)
            return report_own_failure(FAIL_TOTAL);
        if (length > 0 && on_write(NULL, NULL, block, length) < 0)
            return EXIT_WRITE;
        written += length;
    }
    r = la.next_header(ar, &e);
    if (r != ARCHIVE_EOF)
        return r == ARCHIVE_OK || r == ARCHIVE_WARN ? report_own_failure(FAIL_OVERRUN) : report_failure(ar, r);
    put_str("K 0 ");
    put_u64(written);
    put_str("\n");
    return EXIT_DONE;
}

/* list, extract, test, head or decompress; *ar is the reader and *selected the selection, both freed by main. */
static int run_read(const struct args *a, unsigned __int64 maxTotal, void **ar, unsigned __int64 **selected, DWORD *selectedCount)
{
    int result;
    if (a->selectPath != NULL) {
        result = read_selection(a->selectPath, selected, selectedCount);
        if (result != EXIT_DONE)
            return result;
    }
    *ar = la.read_new();
    if (*ar == NULL)
        return report_own_failure(FAIL_NO_READER);
    result = prepare_reader(*ar, a);
    if (result != EXIT_DONE)
        return result;
    if (a->head)
        result = run_head(*ar);
    else if (a->decompress)
        result = run_decompress(*ar, maxTotal);
    else
        result = run(*ar, a->extract, a->test, a->raw, *selected, *selectedCount, maxTotal);
    if (result == EXIT_DONE)
        put_str("D\n");
    return result;
}

/* The archive's file, opened by Pakko as create's stderr; anything else (a console, a pipe) is no place for it. */
static int take_archive_handle(void)
{
    g_archive = GetStdHandle(STD_ERROR_HANDLE);
    return g_archive != NULL && g_archive != INVALID_HANDLE_VALUE && GetFileType(g_archive) == FILE_TYPE_DISK;
}

/* T-F622: decompress's output, a pipe Pakko reads as its stderr; a file or a console is no place for it. */
static int take_data_pipe(void)
{
    g_archive = GetStdHandle(STD_ERROR_HANDLE);
    return g_archive != NULL && g_archive != INVALID_HANDLE_VALUE && GetFileType(g_archive) == FILE_TYPE_PIPE;
}

int __cdecl main(int argc, char **argv)
{
    struct args a = { 0 };
    unsigned __int64 maxTotal = ~0ULL;
    unsigned __int64 *selected = NULL;
    DWORD selectedCount = 0;
    int result;
    void *ar = NULL;

    g_in = GetStdHandle(STD_INPUT_HANDLE);
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    if (!parse_args(argc, argv, &a) || (a.maxTotal != NULL && !parse_u64(a.maxTotal, &maxTotal)))
        return EXIT_USAGE;
    if (a.create && !take_archive_handle())
        return EXIT_USAGE;
    if (a.decompress && !take_data_pipe())
        return EXIT_USAGE;

    result = load();
    if (result != EXIT_LOAD)
        put_version();
    if (result == EXIT_DONE) {
        if (a.probe)
            result = run_probe();
        else if (a.create)
            result = run_create(&a, &ar);
        else
            result = run_read(&a, maxTotal, &ar, &selected, &selectedCount);
    }

    if (ar != NULL && a.create)
        w.write_free(ar);
    else if (ar != NULL)
        la.read_free(ar);
    if (selected != NULL)
        HeapFree(GetProcessHeap(), 0, selected);
    flush_out();
    if (g_outFailed && result == EXIT_DONE)
        result = EXIT_WRITE;
    return result;
}
