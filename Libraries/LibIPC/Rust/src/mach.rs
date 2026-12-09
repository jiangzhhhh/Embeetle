/*
 * Copyright (c) 2026-present, the Ladybird developers.
 *
 * SPDX-License-Identifier: BSD-2-Clause
 */

//! The Mach interface that the transport uses: port rights, messages and file ports.
//!
//! This is one of the crate's two islands of unsafe code. Everything outside it handles ports through `MachPort`,
//! which owns one right and gives it back to the kernel when dropped.

#![allow(unsafe_code)]

use std::ffi::{CStr, c_char, c_int, c_void};
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};

pub type PortName = u32;
pub type KernReturn = i32;

pub const MACH_PORT_NULL: PortName = 0;
pub const MACH_PORT_DEAD: PortName = !0;

pub const KERN_SUCCESS: KernReturn = 0;

pub const MACH_MSG_TYPE_MOVE_RECEIVE: u32 = 16;
pub const MACH_MSG_TYPE_MOVE_SEND: u32 = 17;
pub const MACH_MSG_TYPE_MOVE_SEND_ONCE: u32 = 18;
pub const MACH_MSG_TYPE_COPY_SEND: u32 = 19;
pub const MACH_MSG_TYPE_MAKE_SEND: u32 = 20;
pub const MACH_MSG_TYPE_MAKE_SEND_ONCE: u32 = 21;

pub const MACH_MSGH_BITS_COMPLEX: u32 = 0x8000_0000;

pub const MACH_MSG_PORT_DESCRIPTOR: u8 = 0;
pub const MACH_MSG_OOL_DESCRIPTOR: u8 = 1;
pub const MACH_MSG_VIRTUAL_COPY: u8 = 1;

pub const MACH_SEND_MSG: i32 = 0x1;
pub const MACH_RCV_MSG: i32 = 0x2;
pub const MACH_RCV_LARGE: i32 = 0x4;
// NB: With MACH_RCV_LARGE, a message too large for the buffer names the port it waits on, which a receive on a port set
//     needs to take that message rather than another port's.
const MACH_RCV_LARGE_IDENTITY: i32 = 0x8;
pub const MACH_SEND_TIMEOUT: i32 = 0x10;
pub const MACH_RCV_TIMEOUT: i32 = 0x100;

pub const MACH_MSG_SUCCESS: KernReturn = 0;
pub(crate) const MACH_MSG_MASK: KernReturn = 0x0000_3e00;
const MACH_SEND_INVALID_DATA: KernReturn = 0x1000_0002;
pub const MACH_SEND_INVALID_DEST: KernReturn = 0x1000_0003;
pub const MACH_SEND_TIMED_OUT: KernReturn = 0x1000_0004;
const MACH_SEND_INVALID_VOUCHER: KernReturn = 0x1000_0005;
const MACH_SEND_MSG_TOO_SMALL: KernReturn = 0x1000_0008;
const MACH_SEND_INVALID_REPLY: KernReturn = 0x1000_0009;
pub const MACH_SEND_INVALID_RIGHT: KernReturn = 0x1000_000a;
const MACH_SEND_INVALID_NOTIFY: KernReturn = 0x1000_000b;
pub const MACH_SEND_INVALID_MEMORY: KernReturn = 0x1000_000c;
pub const MACH_SEND_NO_BUFFER: KernReturn = 0x1000_000d;
pub const MACH_SEND_TOO_LARGE: KernReturn = 0x1000_000e;
pub const MACH_SEND_INVALID_TYPE: KernReturn = 0x1000_000f;
const MACH_SEND_INVALID_HEADER: KernReturn = 0x1000_0010;
const MACH_SEND_INVALID_TRAILER: KernReturn = 0x1000_0011;
const MACH_SEND_INVALID_CONTEXT: KernReturn = 0x1000_0012;
const MACH_SEND_INVALID_OPTIONS: KernReturn = 0x1000_0013;
const MACH_SEND_NO_GRANT_DEST: KernReturn = 0x1000_0016;
const MACH_SEND_MSG_FILTERED: KernReturn = 0x1000_0017;
const MACH_RCV_TIMED_OUT: KernReturn = 0x1000_4003;
pub const MACH_RCV_TOO_LARGE: KernReturn = 0x1000_4004;
pub const MACH_RCV_HEADER_ERROR: KernReturn = 0x1000_400b;
pub const MACH_RCV_BODY_ERROR: KernReturn = 0x1000_400c;

pub const MACH_MSG_TIMEOUT_NONE: u32 = 0;

pub const MACH_NOTIFY_SEND_POSSIBLE: i32 = 0o102;
pub const MACH_NOTIFY_NO_SENDERS: i32 = 0o106;
pub const MACH_NOTIFY_SEND_ONCE: i32 = 0o107;
pub const MACH_NOTIFY_DEAD_NAME: i32 = 0o110;

const MACH_PORT_RIGHT_RECEIVE: u32 = 1;
const MACH_PORT_RIGHT_PORT_SET: u32 = 3;

pub const MACH_PORT_TYPE_DNREQUEST: u32 = 0x8000_0000;
pub const MACH_PORT_TYPE_SPREQUEST: u32 = 0x4000_0000;

const MACH_PORT_LIMITS_INFO: i32 = 1;
const MACH_PORT_LIMITS_INFO_COUNT: u32 = 1;
pub(crate) const MACH_PORT_QLIMIT_MAX: i32 = 1024;

pub fn msgh_bits(remote: u32, local: u32) -> u32 {
    remote | (local << 8)
}

pub fn is_valid(name: PortName) -> bool {
    name != MACH_PORT_NULL && name != MACH_PORT_DEAD
}

/// `mach_msg_trailer_t`, which the kernel appends to every received message.
pub const TRAILER_SIZE: usize = 8;
pub const DEFAULT_RECEIVE_BUFFER_SIZE: usize = 65536;

unsafe extern "C" {
    static mach_task_self_: PortName;
    static bootstrap_port: PortName;

    fn mach_msg(
        message: *mut c_void,
        option: i32,
        send_size: u32,
        receive_size: u32,
        receive_name: PortName,
        timeout: u32,
        notify: PortName,
    ) -> KernReturn;
    fn mach_msg_destroy(message: *mut c_void);
    fn mach_port_allocate(task: PortName, right: u32, name: *mut PortName) -> KernReturn;
    fn mach_port_insert_right(task: PortName, name: PortName, right: PortName, right_type: u32) -> KernReturn;
    fn mach_port_deallocate(task: PortName, name: PortName) -> KernReturn;
    fn mach_port_mod_refs(task: PortName, name: PortName, right: u32, delta: i32) -> KernReturn;
    fn mach_port_insert_member(task: PortName, member: PortName, set: PortName) -> KernReturn;
    fn mach_port_extract_member(task: PortName, member: PortName, set: PortName) -> KernReturn;
    fn mach_port_request_notification(
        task: PortName,
        name: PortName,
        message_id: i32,
        sync: u32,
        notify: PortName,
        notify_type: u32,
        previous: *mut PortName,
    ) -> KernReturn;
    fn mach_port_set_attributes(task: PortName, name: PortName, flavor: i32, info: *mut i32, count: u32) -> KernReturn;
    fn mach_port_extract_right(
        task: PortName,
        name: PortName,
        right_type: u32,
        right: *mut PortName,
        acquired_type: *mut u32,
    ) -> KernReturn;
    fn mach_port_type(task: PortName, name: PortName, port_type: *mut u32) -> KernReturn;
    fn vm_deallocate(task: PortName, address: usize, size: usize) -> KernReturn;
    fn mach_error_string(error: KernReturn) -> *const c_char;
    fn fileport_makeport(fd: c_int, port: *mut PortName) -> c_int;
    fn fileport_makefd(port: PortName) -> c_int;
    fn task_get_special_port(task: PortName, which_port: c_int, special_port: *mut PortName) -> KernReturn;
    fn bootstrap_look_up(bootstrap: PortName, service_name: *const c_char, service_port: *mut PortName) -> KernReturn;
    fn bootstrap_register(bootstrap: PortName, service_name: *mut c_char, service_port: PortName) -> KernReturn;
}

fn task_self() -> PortName {
    // NB: The kernel sets up mach_task_self_ before any code runs, and it does not change afterwards.
    unsafe { mach_task_self_ }
}

pub fn error_string(error: KernReturn) -> String {
    // NB: mach_error_string() returns a pointer to a static, NUL-terminated string for any value.
    unsafe { CStr::from_ptr(mach_error_string(error)) }
        .to_string_lossy()
        .into_owned()
}

/// A Mach call's failure, for an `std::io::Error` to carry.
#[derive(Debug)]
pub struct KernelError(pub KernReturn);

impl std::fmt::Display for KernelError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(&error_string(self.0))
    }
}

impl std::error::Error for KernelError {}

impl From<KernelError> for std::io::Error {
    fn from(error: KernelError) -> Self {
        Self::other(error)
    }
}

/// Runs the calling thread at the user-interactive quality of service, as `Threading::Thread::set_qos()` does.
pub fn set_current_thread_qos_to_user_interactive() {
    // NB: The call only changes how the calling thread is scheduled. A thread that keeps its default quality of
    //     service still works, so a failure is not an error.
    unsafe {
        libc::pthread_set_qos_class_self_np(libc::qos_class_t::QOS_CLASS_USER_INTERACTIVE, 0);
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PortRight {
    Send,
    Receive,
    SendOnce,
    PortSet,
}

/// One right to a Mach port, given back to the kernel when dropped.
#[derive(Debug)]
pub struct MachPort {
    name: PortName,
    right: PortRight,
}

impl MachPort {
    pub fn allocate_receive_right() -> Result<Self, KernReturn> {
        Self::allocate(MACH_PORT_RIGHT_RECEIVE, PortRight::Receive)
    }

    pub fn allocate_port_set() -> Result<Self, KernReturn> {
        Self::allocate(MACH_PORT_RIGHT_PORT_SET, PortRight::PortSet)
    }

    fn allocate(kernel_right: u32, right: PortRight) -> Result<Self, KernReturn> {
        let mut name = MACH_PORT_NULL;
        // NB: name points to a local the call writes the new port's name to.
        let result = unsafe { mach_port_allocate(task_self(), kernel_right, &raw mut name) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(Self { name, right })
    }

    /// Takes over a right that this task holds under a name, such as one received in a message.
    pub fn adopt(name: PortName, right: PortRight) -> Self {
        Self { name, right }
    }

    pub fn name(&self) -> PortName {
        self.name
    }

    pub fn right(&self) -> PortRight {
        self.right
    }

    /// Makes a send right to the port this receive right is for.
    pub fn make_send_right(&self) -> Result<Self, KernReturn> {
        assert_eq!(self.right, PortRight::Receive);
        // NB: The call only adds a send right under the receive right's name.
        let result = unsafe { mach_port_insert_right(task_self(), self.name, self.name, MACH_MSG_TYPE_MAKE_SEND) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(Self {
            name: self.name,
            right: PortRight::Send,
        })
    }

    pub fn insert_member(&self, member: &MachPort) -> Result<(), KernReturn> {
        assert_eq!(self.right, PortRight::PortSet);
        // NB: Both names are rights this task holds.
        let result = unsafe { mach_port_insert_member(task_self(), member.name, self.name) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(())
    }

    pub fn extract_member(&self, member: &MachPort) -> Result<(), KernReturn> {
        assert_eq!(self.right, PortRight::PortSet);
        // NB: Both names are rights this task holds.
        let result = unsafe { mach_port_extract_member(task_self(), member.name, self.name) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(())
    }

    /// Takes a member out of this port set by its name, for an owner that no longer holds the member's right here.
    pub fn extract_member_named(&self, member: PortName) -> Result<(), KernReturn> {
        assert_eq!(self.right, PortRight::PortSet);
        // NB: Both are names in this task; a name that is not a member fails without effect.
        let result = unsafe { mach_port_extract_member(task_self(), member, self.name) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(())
    }

    /// Raises the number of messages the port queues, so that a peer can send a burst before this side reads it.
    pub fn raise_queue_limit(&self) {
        assert_eq!(self.right, PortRight::Receive);
        let mut limit = MACH_PORT_QLIMIT_MAX;
        // NB: limit is the one integer of mach_port_limits_t that MACH_PORT_LIMITS_INFO reads.
        unsafe {
            mach_port_set_attributes(
                task_self(),
                self.name,
                MACH_PORT_LIMITS_INFO,
                &raw mut limit,
                MACH_PORT_LIMITS_INFO_COUNT,
            );
        }
    }

    /// Has the kernel send `MACH_NOTIFY_NO_SENDERS` to this receive right once no send right to it is left.
    pub fn request_no_senders_notification(&self) -> Result<(), KernReturn> {
        assert_eq!(self.right, PortRight::Receive);
        let mut previous = MACH_PORT_NULL;
        // NB: previous points to a local that the call writes to.
        let result = unsafe {
            mach_port_request_notification(
                task_self(),
                self.name,
                MACH_NOTIFY_NO_SENDERS,
                0,
                self.name,
                MACH_MSG_TYPE_MAKE_SEND_ONCE,
                &raw mut previous,
            )
        };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        // NB: A registration this replaced gives back its send-once right.
        if is_valid(previous) {
            drop(Self::adopt(previous, PortRight::SendOnce));
        }
        Ok(())
    }

    /// Takes back the request for `MACH_NOTIFY_NO_SENDERS`, before the receive right goes to another owner.
    pub fn cancel_no_senders_notification(&self) -> Result<(), KernReturn> {
        assert_eq!(self.right, PortRight::Receive);
        let previous =
            self.request_notification(MACH_NOTIFY_NO_SENDERS, 0, MACH_PORT_NULL, MACH_MSG_TYPE_MAKE_SEND_ONCE)?;
        drop(previous);
        Ok(())
    }

    /// Makes a send-once right to the port this receive right is for. A message sent through it bypasses the queue
    /// limit, and doesn't count as a sender for `MACH_NOTIFY_NO_SENDERS`.
    pub fn make_send_once_right(&self) -> Result<Self, KernReturn> {
        assert_eq!(self.right, PortRight::Receive);
        make_send_once_right_from_receive_right_named(self.name)
    }
}

/// As `MachPort::make_send_once_right()`, for a receive right that something else owns, and keeps while this runs.
pub fn make_send_once_right_from_receive_right_named(receive_right: PortName) -> Result<MachPort, KernReturn> {
    let mut name = MACH_PORT_NULL;
    let mut acquired_type = 0;
    // NB: name and acquired_type point to locals that the call writes to.
    let result = unsafe {
        mach_port_extract_right(
            task_self(),
            receive_right,
            MACH_MSG_TYPE_MAKE_SEND_ONCE,
            &raw mut name,
            &raw mut acquired_type,
        )
    };
    if result != KERN_SUCCESS {
        return Err(result);
    }
    Ok(MachPort::adopt(name, PortRight::SendOnce))
}

impl MachPort {
    /// The `MACH_PORT_TYPE_*` bits of this name in this task, which include the notification requests made on it.
    pub fn port_type(&self) -> Result<u32, KernReturn> {
        let mut port_type = 0;
        // NB: port_type points to a local that the call writes to.
        let result = unsafe { mach_port_type(task_self(), self.name, &raw mut port_type) };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(port_type)
    }

    /// Asks for `MACH_NOTIFY_SEND_POSSIBLE` on `notify_port` once the queue of the port this send right is for has
    /// room, or at once if it has room already. A port that dies answers with `MACH_NOTIFY_DEAD_NAME` instead.
    ///
    /// Gives back the send-once right of a request on this name that this one replaced.
    pub fn request_send_possible_notification(&self, notify_port: &MachPort) -> Result<Option<Self>, KernReturn> {
        assert_eq!(notify_port.right, PortRight::Receive);
        self.request_notification(
            MACH_NOTIFY_SEND_POSSIBLE,
            1,
            notify_port.name,
            MACH_MSG_TYPE_MAKE_SEND_ONCE,
        )
    }

    /// Takes back a request for `MACH_NOTIFY_SEND_POSSIBLE`, and answers whether it was still armed. One that was not
    /// has fired or is firing, so its notification is on its way.
    pub fn cancel_send_possible_notification(&self) -> bool {
        matches!(
            self.request_notification(
                MACH_NOTIFY_SEND_POSSIBLE,
                0,
                MACH_PORT_NULL,
                MACH_MSG_TYPE_MAKE_SEND_ONCE
            ),
            Ok(Some(_))
        )
    }

    /// Puts back a dead-name request that a send-possible request replaced, with the send-once right it gave back.
    pub fn restore_dead_name_notification(&self, notify_right: Self) {
        assert_eq!(notify_right.right, PortRight::SendOnce);
        let notify_right = std::mem::ManuallyDrop::new(notify_right);
        match self.request_notification(
            MACH_NOTIFY_DEAD_NAME,
            1,
            notify_right.name,
            MACH_MSG_TYPE_MOVE_SEND_ONCE,
        ) {
            // NB: The kernel took the send-once right, and gave back the one this request replaced, if any.
            Ok(replaced) => drop(replaced),
            Err(_) => drop(std::mem::ManuallyDrop::into_inner(notify_right)),
        }
    }

    fn request_notification(
        &self,
        message_id: i32,
        sync: u32,
        notify: PortName,
        notify_type: u32,
    ) -> Result<Option<Self>, KernReturn> {
        let mut previous = MACH_PORT_NULL;
        // NB: previous points to a local that the call writes to.
        let result = unsafe {
            mach_port_request_notification(
                task_self(),
                self.name,
                message_id,
                sync,
                notify,
                notify_type,
                &raw mut previous,
            )
        };
        if result != KERN_SUCCESS {
            return Err(result);
        }
        Ok(is_valid(previous).then(|| Self::adopt(previous, PortRight::SendOnce)))
    }
}

impl Drop for MachPort {
    fn drop(&mut self) {
        if !is_valid(self.name) {
            return;
        }
        // NB: This MachPort owns one right of its kind under its name.
        unsafe {
            match self.right {
                PortRight::Send | PortRight::SendOnce => {
                    mach_port_deallocate(task_self(), self.name);
                }
                PortRight::Receive => {
                    mach_port_mod_refs(task_self(), self.name, MACH_PORT_RIGHT_RECEIVE, -1);
                }
                PortRight::PortSet => {
                    mach_port_mod_refs(task_self(), self.name, MACH_PORT_RIGHT_PORT_SET, -1);
                }
            }
        }
    }
}

/// Wraps a file descriptor in a send right to a file port, closing the descriptor.
pub fn file_port_from_fd(fd: OwnedFd) -> Result<MachPort, std::io::Error> {
    let mut name = MACH_PORT_NULL;
    // NB: fd is open and name points to a local the call writes to.
    let result = unsafe { fileport_makeport(fd.as_raw_fd(), &raw mut name) };
    if result != 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(MachPort::adopt(name, PortRight::Send))
}

/// Opens a file descriptor for the file a file port refers to, giving the send right back.
pub fn fd_from_file_port(port: MachPort) -> Result<OwnedFd, std::io::Error> {
    // NB: The port is a send right this function owns.
    let fd = unsafe { fileport_makefd(port.name()) };
    if fd < 0 {
        return Err(std::io::Error::last_os_error());
    }
    // NB: fileport_makefd() returned a new descriptor that nothing else owns.
    let descriptor = unsafe { OwnedFd::from_raw_fd(fd) };
    // NB: IPC::File::decode() makes its descriptors close-on-exec too.
    if unsafe { libc::fcntl(fd, libc::F_SETFD, libc::FD_CLOEXEC) } < 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(descriptor)
}

#[cfg(not(feature = "codec-only"))]
mod messages;
#[cfg(not(feature = "codec-only"))]
pub use messages::*;
