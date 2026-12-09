#include "InProcessStorage.h"
#include <LibWeb/HTML/Scripting/Environments.h>
#include <LibWebCommon/StorageAPI/StorageKey.h>

namespace Embeetle {

using namespace Web::StorageAPI;

StorageAreaConnection InProcessStorage::snapshot(StorageAreaId id, Area const& area)
{
    StorageAreaConnection result { .id = id, .keys = {}, .values = {}, .usage = area.usage };
    result.keys.ensure_capacity(area.items.size());
    result.values.ensure_capacity(area.items.size());
    for (auto const& item : area.items) {
        result.keys.unchecked_append(item.key);
        result.values.unchecked_append(item.value);
    }
    return result;
}

StorageAreaConnection InProcessStorage::connect_to_storage_area_for_environment(Web::PageId page, StorageEndpointType endpoint, Web::HTML::EnvironmentSettingsObject const& environment)
{
    if (endpoint != StorageEndpointType::LocalStorage && endpoint != StorageEndpointType::SessionStorage)
        return {};
    auto key = obtain_a_storage_key(environment.origin());
    if (!key.has_value())
        return {};

    Optional<Web::PageId> session;
    if (endpoint == StorageEndpointType::SessionStorage)
        session = page;
    // localStorage 按源共享，sessionStorage 再按 SDK 内部的顶层页面 ID 隔离。
    auto partition = MUST(String::formatted("{}:{}", session.has_value() ? session->value() : 0, key->to_string()));
    auto id = m_partitions.ensure(partition, [&] {
        StorageAreaId id { m_next_area++ };
        m_areas.set(id, Area { .partition = partition, .session = session, .items = {} });
        return id;
    });
    return snapshot(id, m_areas.get(id).value());
}

void InProcessStorage::set_storage_item(StorageAreaId id, Utf16String const& key, Utf16String const& value, String const&)
{
    auto entry = m_areas.get(id);
    if (!entry.has_value())
        return;
    auto& area = entry.value();
    auto previous = area.items.get(key);
    auto replaced_bytes = previous.has_value() ? storage_quota_size(key) + storage_quota_size(previous.value()) : 0;
    auto usage = area.usage - replaced_bytes + storage_quota_size(key) + storage_quota_size(value);
    auto endpoint = area.session.has_value() ? StorageEndpointType::SessionStorage : StorageEndpointType::LocalStorage;
    if (usage > quota_for(endpoint).value()) {
        auto current = snapshot(id, area);
        storage_area_did_refuse_write(id, move(current.keys), move(current.values));
        return;
    }
    area.items.set(key, value);
    area.usage = usage;
    storage_area_did_acknowledge_write(id);
}

void InProcessStorage::remove_storage_item(StorageAreaId id, Utf16String const& key, String const&)
{
    auto entry = m_areas.get(id);
    if (!entry.has_value())
        return;
    auto& area = entry.value();
    auto value = area.items.get(key);
    if (value.has_value()) {
        area.usage -= storage_quota_size(key) + storage_quota_size(value.value());
        area.items.remove(key);
    }
    storage_area_did_acknowledge_write(id);
}

void InProcessStorage::clear_storage_area(StorageAreaId id, String const&)
{
    auto entry = m_areas.get(id);
    if (!entry.has_value())
        return;
    auto& area = entry.value();
    area.items.clear();
    area.usage = 0;
    storage_area_did_acknowledge_write(id);
}

void InProcessStorage::discard_session(Web::PageId session)
{
    m_areas.remove_all_matching([&](auto const&, Area const& area) {
        if (area.session != session)
            return false;
        m_partitions.remove(area.partition);
        return true;
    });
}

}
