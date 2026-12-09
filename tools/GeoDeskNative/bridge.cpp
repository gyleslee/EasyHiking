#include <geodesk/geodesk.h>
#include <geodesk/geom/Box.h>
#include <geodesk/format/GeoJsonFormatter.h>
#include <geodesk/feature/MemberIterator.h>
#include <clarisma/util/DynamicStackBuffer.h>
#include <cmath>
#include <cstdio>
#include <exception>
#include <string>
#include <unordered_set>
#include <utility>

#define HG_EXPORT extern "C" __declspec(dllexport)
namespace {
using Callback = int (*)(void*, const char*, size_t);
void writeError(char* error, size_t capacity, const char* message) noexcept
{
    if (error && capacity) std::snprintf(error, capacity, "%s", message);
}

void appendRouteWays(const geodesk::Feature& relation, std::unordered_set<int64_t>& visited,
    std::unordered_set<int64_t>& ways, std::string& json, unsigned depth)
{
    if (depth >= 16 || !visited.insert(relation.id()).second) return;
    for (auto member : relation.members())
    {
        if (ways.size() >= 20000) break;
        if (member.isRelation()) appendRouteWays(member, visited, ways, json, depth + 1);
        else if (member.isWay() && ways.insert(member.id()).second)
        {
            if (ways.size() > 1) json += ',';
            json += std::to_string(member.id());
        }
    }
}

void appendString(std::string& json, std::string_view value)
{
    const char* hex = "0123456789abcdef";
    json += '"';
    for (unsigned char c : value)
    {
        if (c == '"' || c == '\\') { json += '\\'; json += char(c); }
        else if (c < 0x20) { json += "\\u00"; json += hex[c >> 4]; json += hex[c & 15]; }
        else json += char(c);
    }
    json += '"';
}

void appendTags(std::string& json, const geodesk::Feature& feature)
{
    json += '{';
    bool comma = false;
    for (auto tag : feature.tags())
    {
        if (comma) json += ',';
        comma = true;
        appendString(json, tag.key());
        json += ':';
        appendString(json, std::string(tag.value()));
    }
    json += '}';
}

// Keep the stored member order, including repeated occurrences. Detect missing
// tiles on the same iterator that supplies the members and their original roles.
void appendMembers(std::string& json, const geodesk::Feature& relation, geodesk::GeoJsonFormatter& formatter,
    std::unordered_set<int64_t>& path, unsigned& count, bool& incomplete, unsigned depth)
{
    json += '[';
    auto body = relation.ptr().bodyptr();
    if (!body || relation.bounds().isEmpty() || depth >= 24 || !path.insert(relation.id()).second)
    {
        incomplete = true;
        json += ']';
        return;
    }
    geodesk::MemberIterator iterator(relation.store(), body);
    bool comma = false;
    for (auto ptr = iterator.next(); !ptr.isNull(); ptr = iterator.next())
    {
        if (++count > 30000 || json.size() > 7 * 1024 * 1024) { incomplete = true; break; }
        if (comma) json += ',';
        comma = true;
        geodesk::Feature member(relation.store(), ptr);
        json += "{\"id\":" + std::to_string(member.id()) + ",\"type\":";
        appendString(json, member.typeName());
        json += ",\"role\":";
        appendString(json, iterator.currentRole());
        if (member.isRelation())
        {
            json += ",\"members\":";
            appendMembers(json, member, formatter, path, count, incomplete, depth + 1);
        }
        else
        {
            clarisma::DynamicStackBuffer<2048> buffer;
            formatter.writeFeature(buffer, member.store(), ptr);
            if (json.size() + buffer.length() > 7 * 1024 * 1024) incomplete = true;
            else
            {
                json += ",\"feature\":";
                json.append(buffer.data(), buffer.length());
                if (member.isWay())
                {
                    auto nodes = member.nodes();
                    int64_t first = 0, last = 0;
                    bool hasFirst = false;
                    for (auto node : nodes)
                    {
                        if (!hasFirst) { first = node.id(); hasFirst = true; }
                        last = node.id();
                    }
                    json += ",\"startNode\":" + std::to_string(first) + ",\"endNode\":" + std::to_string(last);
                }
            }
        }
        json += '}';
    }
    incomplete = incomplete || iterator.anyTilesMissing() || !comma;
    path.erase(relation.id());
    json += ']';
}
}

HG_EXPORT int hg_geodesk_abi() noexcept { return 1; }
HG_EXPORT int hg_geodesk_open(const char* path, void** handle, char* error, size_t capacity) noexcept
{
    if (!path || !handle) return -2;
    *handle = nullptr;
    try
    {
        *handle = new geodesk::Features(path);
        return 0;
    }
    catch (const std::exception& ex) { writeError(error, capacity, ex.what()); return -1; }
    catch (...) { writeError(error, capacity, "Unknown GeoDesk open failure"); return -1; }
}

HG_EXPORT void hg_geodesk_close(void* handle) noexcept
{
    delete static_cast<geodesk::Features*>(handle);
}

// The borrowed UTF-8 data expires when the callback returns. Serialized calls per
// handle are required; no GeoDesk pointer or allocated result crosses the ABI.
static int queryFeatures(void* handle, const char* query, double west, double south,
    double east, double north, unsigned limit, bool routeMembers, bool routingNodes, Callback callback, void* context,
    char* error, size_t capacity) noexcept
{
    if (!handle || !query || !callback || !limit || !std::isfinite(west) || !std::isfinite(south) ||
        !std::isfinite(east) || !std::isfinite(north) || west < -180 || east > 180 ||
        south < -86 || north > 86 || west > east || south > north) return -2;
    try
    {
        auto& features = *static_cast<geodesk::Features*>(handle);
        auto view = features(query)(geodesk::Box::ofWSEN(west, south, east, north));
        clarisma::DynamicStackBuffer<2048> buffer;
        geodesk::GeoJsonFormatter formatter;
        unsigned count = 0;
        for (auto feature : view)
        {
            if (count == limit) return 2;
            if (routeMembers && feature.isRelation())
            {
                std::string json = "{\"id\":" + std::to_string(feature.id()) + ",\"properties\":";
                appendTags(json, feature);
                json += ",\"members\":";
                std::unordered_set<int64_t> path;
                unsigned members = 0;
                bool incomplete = false;
                appendMembers(json, feature, formatter, path, members, incomplete, 0);
                json += incomplete ? ",\"incomplete\":true}" : ",\"incomplete\":false}";
                if (callback(context, json.data(), json.size()) != 0) return 1;
                ++count;
                continue;
            }
            buffer.clear();
            formatter.writeFeature(buffer, view.store(), feature.ptr());
            std::string json;
            if (routingNodes && feature.isWay())
            {
                json.assign(buffer.data(), buffer.length());
                json.pop_back();
                json += ",\"routingNodeIds\":[";
                bool comma = false;
                for (auto node : feature.nodes())
                {
                    if (comma) json += ',';
                    comma = true;
                    json += std::to_string(node.id());
                }
                json += "]}";
            }
            else if (feature.isRelation())
            {
                std::string route = feature["route"];
                if (route == "hiking" || route == "foot" || route == "walking" ||
                    route == "bicycle" || route == "mtb")
                {
                    json.assign(buffer.data(), buffer.length());
                    json.pop_back(); // Final closing brace of the GeoJSON feature.
                    json += ",\"memberWayIds\":[";
                    std::unordered_set<int64_t> visited, ways;
                    appendRouteWays(feature, visited, ways, json, 0);
                    json += "]}";
                }
            }
            if (callback(context, json.empty() ? buffer.data() : json.data(),
                json.empty() ? buffer.length() : json.size()) != 0) return 1;
            ++count;
        }
        return 0;
    }
    catch (const std::exception& ex) { writeError(error, capacity, ex.what()); return -1; }
    catch (...) { writeError(error, capacity, "Unknown GeoDesk query failure"); return -1; }
}

HG_EXPORT int hg_geodesk_query(void* handle, const char* query, double west, double south,
    double east, double north, unsigned limit, bool routeMembers, Callback callback, void* context,
    char* error, size_t capacity) noexcept
{
    return queryFeatures(handle, query, west, south, east, north, limit, routeMembers, false, callback, context, error, capacity);
}

HG_EXPORT int hg_geodesk_query_routing(void* handle, const char* query, double west, double south,
    double east, double north, unsigned limit, Callback callback, void* context,
    char* error, size_t capacity) noexcept
{
    return queryFeatures(handle, query, west, south, east, north, limit, false, true, callback, context, error, capacity);
}
