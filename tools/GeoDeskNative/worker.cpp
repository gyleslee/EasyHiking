#include <windows.h>
#include <fcntl.h>
#include <io.h>
#include <array>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>

extern "C" int hg_geodesk_open(const char*, void**, char*, size_t) noexcept;
extern "C" void hg_geodesk_close(void*) noexcept;
using Callback = int (*)(void*, const char*, size_t);
extern "C" int hg_geodesk_query(void*, const char*, double, double, double, double,
    unsigned, bool, Callback, void*, char*, size_t) noexcept;
extern "C" int hg_geodesk_query_routing(void*, const char*, double, double, double, double,
    unsigned, Callback, void*, char*, size_t) noexcept;

namespace {
constexpr unsigned maxPayload = 32768;
constexpr unsigned maxObjectSize = 8 * 1024 * 1024;
constexpr size_t maxSources = 4;
constexpr uint64_t maxResponse = 32ULL * 1024 * 1024;
struct Frame { uint32_t id, code, bytes; };
static_assert(sizeof(Frame) == 12);
struct Source { void* handle; HANDLE guard; };
using Sources = std::unordered_map<std::string, Source>;

bool emit(uint32_t id, uint32_t code, const char* data, size_t bytes)
{
    Frame frame{id, code, static_cast<uint32_t>(bytes)};
    return fwrite(&frame, sizeof(frame), 1, stdout) == 1 &&
        (!bytes || fwrite(data, 1, bytes, stdout) == bytes) && fflush(stdout) == 0;
}
bool text(uint32_t id, uint32_t code, const char* message)
{
    return emit(id, code, message, strlen(message));
}

void close(Source& source)
{
    hg_geodesk_close(source.handle);
    CloseHandle(source.guard);
}

std::wstring widePath(const std::string& path)
{
    auto size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path.c_str(), -1, nullptr, 0);
    if (size <= 0) return {};
    std::wstring wide(size, L'\0');
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path.c_str(), -1, wide.data(), size))
        return {};
    return wide;
}

std::string legacyNativePath(const std::wstring& path)
{
    BOOL replaced = FALSE;
    auto size = WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, path.c_str(), -1,
        nullptr, 0, nullptr, &replaced);
    if (size <= 0 || replaced) return {};
    std::string native(size, '\0');
    if (!WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, path.c_str(), -1,
        native.data(), size, nullptr, &replaced) || replaced)
        return {};
    return native;
}

bool registerSource(const Frame& frame, const std::string& payload, Sources& sources)
{
    if (payload.size() <= 32 || payload.find('\0') != std::string::npos || sources.size() >= maxSources)
        return text(frame.id, 3, "数据源登记格式无效，或已达到同时打开上限。");
    const auto id = payload.substr(0, 32);
    if (sources.contains(id)) return text(frame.id, 3, "数据源已登记。");
    const auto path = payload.substr(32);
    const auto wide = widePath(path);
    if (wide.empty()) return text(frame.id, 3, "GOL 文件路径不是有效的 Unicode。");
    const auto nativePath = GetACP() == CP_UTF8 ? path : legacyNativePath(wide);
    if (nativePath.empty())
        return text(frame.id, 3, "此 Windows 版本的进程代码页无法表示 GOL 路径中的字符。");
    const auto guard = CreateFileW(wide.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (guard == INVALID_HANDLE_VALUE)
        return text(frame.id, 3, "GOL 无法打开，文件缺失、已断开或被写入锁定。");
    LARGE_INTEGER length{};
    uint32_t magic = 0;
    DWORD received = 0;
    if (!GetFileSizeEx(guard, &length) || length.QuadPart < 4096 ||
        !ReadFile(guard, &magic, sizeof(magic), &received, nullptr) ||
        received != sizeof(magic) || magic != 0x1ce50d6e)
    {
        CloseHandle(guard);
        return text(frame.id, 3, "GOL 文件已截断或文件头不正确。");
    }
    std::array<char, 2048> error{};
    void* handle = nullptr;
    if (hg_geodesk_open(nativePath.c_str(), &handle, error.data(), error.size()) != 0)
    {
        CloseHandle(guard);
        return text(frame.id, 3, "GeoDesk 无法读取此 GOL，请检查格式、路径及完整性。");
    }
    sources.emplace(id, Source{handle, guard});
    return emit(frame.id, 0, nullptr, 0);
}

struct Reply { uint32_t requestId; uint64_t bytes; bool limit; };
int receiveObject(void* context, const char* json, size_t size)
{
    auto& reply = *static_cast<Reply*>(context);
    if (size > maxObjectSize || reply.bytes + size > maxResponse)
    {
        reply.limit = true;
        return 1;
    }
    reply.bytes += size;
    return !emit(reply.requestId, 1, json, size);
}

bool query(const Frame& frame, const std::string& payload, Sources& sources)
{
    constexpr size_t prefix = 32 + sizeof(double) * 4 + sizeof(uint32_t);
    if (payload.size() <= prefix || payload.find('\0', prefix) != std::string::npos)
        return text(frame.id, 3, "查询请求格式无效。");
    auto source = sources.find(payload.substr(0, 32));
    if (source == sources.end()) return text(frame.id, 3, "查询数据源尚未登记。");
    std::array<double, 4> bounds{};
    uint32_t limit;
    memcpy(bounds.data(), payload.data() + 32, sizeof(double) * 4);
    memcpy(&limit, payload.data() + 32 + sizeof(double) * 4, sizeof(limit));
    if (limit == 0 || limit > 40000) return text(frame.id, 3, "查询要素上限无效。");
    Reply reply{frame.id, 0, false};
    std::array<char, 2048> error{};
    auto code = frame.code == 5
        ? hg_geodesk_query_routing(source->second.handle, payload.c_str() + prefix,
            bounds[0], bounds[1], bounds[2], bounds[3], limit, receiveObject, &reply, error.data(), error.size())
        : hg_geodesk_query(source->second.handle, payload.c_str() + prefix,
            bounds[0], bounds[1], bounds[2], bounds[3], limit, frame.code == 4, receiveObject, &reply, error.data(), error.size());
    if (code == 2 || reply.limit) return text(frame.id, 2, "超过单次查询预算。");
    if (code != 0) return text(frame.id, 3, "GeoDesk 空间查询失败。");
    return emit(frame.id, 0, nullptr, 0);
}
}

int main()
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    HANDLE memoryJob = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY;
    limits.ProcessMemoryLimit = 1024ULL * 1024 * 1024;
    const bool hardLimit = memoryJob && SetInformationJobObject(memoryJob, JobObjectExtendedLimitInformation,
        &limits, sizeof(limits)) && AssignProcessToJobObject(memoryJob, GetCurrentProcess());
    if (memoryJob && !hardLimit) { CloseHandle(memoryJob); memoryJob = nullptr; }
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    Sources sources;
    Frame frame;
    while (fread(&frame, sizeof(frame), 1, stdin) == 1)
    {
        if (frame.bytes > maxPayload) return 5;
        std::string payload(frame.bytes, '\0');
        if (frame.bytes && fread(payload.data(), 1, frame.bytes, stdin) != frame.bytes) break;
        bool sent = false;
        switch (frame.code)
        {
            case 0:
                sent = text(frame.id, 0, GetACP() == CP_UTF8
                    ? (hardLimit ? "1:UTF-8:job" : "1:UTF-8:soft")
                    : (hardLimit ? "1:legacy:job" : "1:legacy:soft"));
                break;
            case 1: sent = registerSource(frame, payload, sources); break;
            case 2: sent = query(frame, payload, sources); break;
            case 4: sent = query(frame, payload, sources); break;
            case 5: sent = query(frame, payload, sources); break;
            case 3:
                if (auto found = sources.find(payload); found != sources.end())
                { close(found->second); sources.erase(found); }
                sent = emit(frame.id, 0, nullptr, 0);
                break;
            default: sent = text(frame.id, 3, "不支持的查询命令。"); break;
        }
        if (!sent) break;
    }
    for (auto& [_, source] : sources) close(source);
    if (memoryJob) CloseHandle(memoryJob);
}
