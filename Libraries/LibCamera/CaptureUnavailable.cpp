/*
 * SPDX-License-Identifier: BSD-2-Clause
 */

#include <LibCamera/ClientConnection.h>

namespace Camera {

NonnullRefPtr<CaptureStream::CreatePromise> CaptureStream::create(StringView, u64, StreamRequest, FrameCallback)
{
    return CreatePromise::rejected(Error::from_string_literal("No camera server transport factory is installed"));
}

CaptureStream::~CaptureStream() = default;

size_t ClientConnection::capture_stream_count_for_testing()
{
    return 0;
}

}
