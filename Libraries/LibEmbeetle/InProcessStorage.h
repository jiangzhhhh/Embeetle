#pragma once

#include <AK/HashMap.h>
#include <LibWeb/StorageAPI/StorageAreaMirrorClient.h>

namespace Embeetle {

class InProcessStorage final : public Web::StorageAPI::StorageAreaMirrorClient {
public:
    void discard_session(Web::PageId);

private:
    using StorageAreaConnection = Web::StorageAPI::StorageAreaConnection;
    using StorageAreaId = Web::StorageAPI::StorageAreaId;
    using StorageEndpointType = Web::StorageAPI::StorageEndpointType;

    struct Area {
        String partition;
        Optional<Web::PageId> session;
        OrderedHashMap<Utf16String, Utf16String> items;
        u64 usage { 0 };
    };

    virtual StorageAreaConnection connect_to_storage_area(Web::PageId, StorageEndpointType, Web::HTML::EnvironmentId const&) override { return {}; }
    virtual StorageAreaConnection connect_to_storage_area_for_environment(Web::PageId, StorageEndpointType, Web::HTML::EnvironmentSettingsObject const&) override;
    virtual void disconnect_from_storage_area(StorageAreaId) override { }
    virtual void set_storage_item(StorageAreaId, Utf16String const&, Utf16String const&, String const&) override;
    virtual void remove_storage_item(StorageAreaId, Utf16String const&, String const&) override;
    virtual void clear_storage_area(StorageAreaId, String const&) override;

    static StorageAreaConnection snapshot(StorageAreaId, Area const&);

    HashMap<String, StorageAreaId> m_partitions;
    HashMap<StorageAreaId, Area> m_areas;
    u64 m_next_area { 1 };
};

}
