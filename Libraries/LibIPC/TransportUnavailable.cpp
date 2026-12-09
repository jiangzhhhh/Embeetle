#include <LibCore/Notifier.h>
#include <LibIPC/Transport.h>

namespace IPC {

// 浏览器接口与嵌入版共用消息类型，嵌入版无法建立跨进程连接。
ErrorOr<Transport::Paired> Transport::create_paired() { return Error::from_errno(ENOTSUP); }

#if defined(AK_OS_MACOS) || defined(AK_OS_IOS)
ErrorOr<NonnullOwnPtr<Transport>> Transport::create(Core::MachPort, Core::MachPort) { return Error::from_errno(ENOTSUP); }
void Transport::raise_receive_queue_limit(Core::MachPort const&) { }
#else
ErrorOr<NonnullOwnPtr<Transport>> Transport::from_socket(NonnullOwnPtr<Core::LocalSocket>) { return Error::from_errno(ENOTSUP); }
ErrorOr<NonnullOwnPtr<Transport>> Transport::adopt_socket(Core::SocketHandle, ByteBuffer, Vector<Attachment>) { return Error::from_errno(ENOTSUP); }
#    if defined(AK_OS_WINDOWS)
ErrorOr<NonnullOwnPtr<Transport>> Transport::adopt_pipe(Core::Handle, ByteBuffer) { return Error::from_errno(ENOTSUP); }
void Transport::set_disconnects_when_peer_stops_reading(bool) { }
#    else
ErrorOr<NonnullOwnPtr<Transport>> Transport::adopt_fd(int fd, ByteBuffer, Vector<Attachment>)
{
    auto file = File::adopt_fd(fd);
    return Error::from_errno(ENOTSUP);
}
#    endif
#endif

Transport::~Transport() = default;
void Transport::set_up_read_hook(Function<void()>) { }
void Transport::set_incoming_message_observer(Function<void(ReadonlyBytes)>) { }
bool Transport::is_open() const { return false; }
void Transport::close() { }
void Transport::close_after_sending_all_pending_messages() { }
void Transport::wait_until_readable(Optional<MonotonicTime>) { }
void Transport::interrupt_wait_until_readable() { }
void Transport::flush() { }
void Transport::wait_until_incoming_is_current() { }
ErrorOr<void> Transport::post_message(MessageDataType, Vector<Attachment>&) { return Error::from_errno(ENOTSUP); }
Transport::ShouldShutdown Transport::read_as_many_messages_as_possible_without_blocking(Function<void(Message&&)>&&) { return ShouldShutdown::Yes; }
ErrorOr<TransportHandle> Transport::release_for_transfer() { return Error::from_errno(ENOTSUP); }

}
