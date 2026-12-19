#include <jni.h>
#include <android/log.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <string>
#include <sys/stat.h>
#include <unistd.h>
#include <vector>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavformat/avio.h>
#include <libavutil/avutil.h>
#include <libavutil/channel_layout.h>
#include <libavutil/dict.h>
#include <libavutil/error.h>
#include <libavutil/frame.h>
#include <libavutil/log.h>
#include <libavutil/mathematics.h>
#include <libavutil/mem.h>
#include <libavutil/samplefmt.h>
}

#define LOG_TAG "JeekFfmpeg"
#define LOGW(...) __android_log_print(ANDROID_LOG_WARN, LOG_TAG, __VA_ARGS__)

namespace {

constexpr int kEncodingPcm16Bit = 2; // android.media.AudioFormat.ENCODING_PCM_16BIT
constexpr int kEncodingPcmFloat = 4; // android.media.AudioFormat.ENCODING_PCM_FLOAT
constexpr int kAvioBufferSize = 32 * 1024;
constexpr int kMaxSliceFrames = 2048; // ~46ms @ 44.1kHz for smooth progress & accurate CUE clipping
constexpr int kMaxChannels = 8;
constexpr int kMaxConsecutiveDecodeErrors = 64;
constexpr int kMaxTrimPackets = 4000;

struct FdIoState {
    int fd = -1;
    int64_t pos = 0;
    int64_t size = -1;

    explicit FdIoState(int raw_fd) : fd(raw_fd) {
        struct stat st {};
        if (fd >= 0 && ::fstat(fd, &st) == 0 && S_ISREG(st.st_mode)) {
            size = static_cast<int64_t>(st.st_size);
        }
    }

    ~FdIoState() {
        if (fd >= 0) {
            ::close(fd);
            fd = -1;
        }
    }

    FdIoState(const FdIoState&) = delete;
    FdIoState& operator=(const FdIoState&) = delete;
};

int fd_read_packet(void* opaque, uint8_t* buf, int buf_size) {
    auto* st = static_cast<FdIoState*>(opaque);
    if (!st || st->fd < 0 || buf_size <= 0) return AVERROR_EOF;
    ssize_t n;
    do {
        n = ::pread(st->fd, buf, static_cast<size_t>(buf_size), static_cast<off_t>(st->pos));
    } while (n < 0 && errno == EINTR);
    if (n < 0) return AVERROR(errno);
    if (n == 0) return AVERROR_EOF;
    st->pos += n;
    return static_cast<int>(n);
}

int64_t fd_seek(void* opaque, int64_t offset, int whence) {
    auto* st = static_cast<FdIoState*>(opaque);
    if (!st || st->fd < 0) return AVERROR(EINVAL);
    if (whence == AVSEEK_SIZE) {
        if (st->size >= 0) return st->size;
        struct stat info {};
        if (::fstat(st->fd, &info) == 0) {
            st->size = static_cast<int64_t>(info.st_size);
            return st->size;
        }
        return AVERROR(ENOSYS);
    }
    int base_whence = whence & ~AVSEEK_FORCE;
    int64_t target = -1;
    if (base_whence == SEEK_SET) {
        target = offset;
    } else if (base_whence == SEEK_CUR) {
        target = st->pos + offset;
    } else if (base_whence == SEEK_END) {
        if (st->size < 0) {
            struct stat info {};
            if (::fstat(st->fd, &info) == 0) st->size = static_cast<int64_t>(info.st_size);
        }
        if (st->size < 0) return AVERROR(EINVAL);
        target = st->size + offset;
    } else {
        return AVERROR(EINVAL);
    }
    if (target < 0) return AVERROR(EINVAL);
    st->pos = target;
    return st->pos;
}

bool open_format_from_fd(int fd, const char* filename_hint,
                         std::unique_ptr<FdIoState>& io_out,
                         AVFormatContext*& fmt_out) {
    io_out = std::make_unique<FdIoState>(fd);
    if (io_out->fd < 0) return false;

    auto* avio_buf = static_cast<uint8_t*>(av_malloc(kAvioBufferSize));
    if (!avio_buf) return false;

    AVIOContext* avio = avio_alloc_context(
        avio_buf, kAvioBufferSize, 0, io_out.get(), &fd_read_packet, nullptr, &fd_seek);
    if (!avio) {
        av_free(avio_buf);
        return false;
    }
    avio->seekable = AVIO_SEEKABLE_NORMAL;

    AVFormatContext* fmt = avformat_alloc_context();
    if (!fmt) {
        avio_context_free(&avio);
        return false;
    }
    fmt->pb = avio;
    fmt->flags |= AVFMT_FLAG_CUSTOM_IO;

    const char* url = (filename_hint && filename_hint[0] != '\0') ? filename_hint : "";
    int ret = avformat_open_input(&fmt, url, nullptr, nullptr);
    if (ret < 0) {
        // avformat_open_input frees fmt on failure, but does NOT free custom pb.
        if (avio) {
            av_freep(&avio->buffer);
            avio_context_free(&avio);
        }
        return false;
    }

    ret = avformat_find_stream_info(fmt, nullptr);
    if (ret < 0) {
        AVIOContext* pb = fmt->pb;
        fmt->pb = nullptr;
        avformat_close_input(&fmt);
        if (pb) {
            av_freep(&pb->buffer);
            avio_context_free(&pb);
        }
        return false;
    }

    fmt_out = fmt;
    return true;
}

void close_format(AVFormatContext*& fmt) {
    if (!fmt) return;
    AVIOContext* pb = fmt->pb;
    fmt->pb = nullptr;
    avformat_close_input(&fmt);
    if (pb) {
        av_freep(&pb->buffer);
        avio_context_free(&pb);
    }
}

int64_t compute_duration_us(AVFormatContext* fmt, int stream_idx) {
    if (stream_idx >= 0 && stream_idx < static_cast<int>(fmt->nb_streams)) {
        AVStream* st = fmt->streams[stream_idx];
        if (st->duration != AV_NOPTS_VALUE && st->duration > 0) {
            int64_t us = av_rescale_q(st->duration, st->time_base, AVRational{1, 1000000});
            if (us > 0) return us;
        }
    }
    if (fmt->duration != AV_NOPTS_VALUE && fmt->duration > 0) {
        return av_rescale_q(fmt->duration, AV_TIME_BASE_Q, AVRational{1, 1000000});
    }
    return 0;
}

bool wants_float_output(const AVCodecContext* ctx) {
    if (ctx->bits_per_raw_sample > 16 || ctx->bits_per_coded_sample > 16) return true;
    switch (ctx->sample_fmt) {
        case AV_SAMPLE_FMT_S32:
        case AV_SAMPLE_FMT_S32P:
        case AV_SAMPLE_FMT_FLT:
        case AV_SAMPLE_FMT_FLTP:
        case AV_SAMPLE_FMT_DBL:
        case AV_SAMPLE_FMT_DBLP:
            return true;
        default:
            return false;
    }
}

inline float sanitize_float(float v) {
    return std::isfinite(v) ? v : 0.0f;
}

inline int16_t float_to_s16(float v) {
    if (!std::isfinite(v)) return 0;
    float scaled = std::clamp(v, -1.0f, 1.0f) * 32767.0f;
    return static_cast<int16_t>(std::lrintf(scaled));
}

void convert_samples_to_interleaved(
    const AVFrame* frame,
    int start_sample,
    int sample_count,
    int channels,
    int target_encoding,
    std::vector<uint8_t>& out) {
    if (sample_count <= 0 || channels <= 0) return;
    const auto fmt = static_cast<AVSampleFormat>(frame->format);

    if (target_encoding == kEncodingPcm16Bit) {
        const size_t total = static_cast<size_t>(sample_count) * static_cast<size_t>(channels);
        const size_t old_bytes = out.size();
        out.resize(old_bytes + total * sizeof(int16_t));
        auto* dst = reinterpret_cast<int16_t*>(out.data() + old_bytes);

        switch (fmt) {
            case AV_SAMPLE_FMT_S16: {
                const auto* src = reinterpret_cast<const int16_t*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                std::memcpy(dst, src, total * sizeof(int16_t));
                return;
            }
            case AV_SAMPLE_FMT_S16P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const int16_t*>(frame->extended_data[c]);
                        *dst++ = plane[s];
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_U8: {
                const uint8_t* src = frame->data[0] + static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) {
                    dst[k] = static_cast<int16_t>((static_cast<int>(src[k]) - 128) << 8);
                }
                return;
            }
            case AV_SAMPLE_FMT_U8P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const uint8_t* plane = frame->extended_data[c];
                        *dst++ = static_cast<int16_t>((static_cast<int>(plane[s]) - 128) << 8);
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_S32: {
                const auto* src = reinterpret_cast<const int32_t*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = static_cast<int16_t>(src[k] >> 16);
                return;
            }
            case AV_SAMPLE_FMT_S32P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const int32_t*>(frame->extended_data[c]);
                        *dst++ = static_cast<int16_t>(plane[s] >> 16);
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_FLT: {
                const auto* src = reinterpret_cast<const float*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = float_to_s16(src[k]);
                return;
            }
            case AV_SAMPLE_FMT_FLTP: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const float*>(frame->extended_data[c]);
                        *dst++ = float_to_s16(plane[s]);
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_DBL: {
                const auto* src = reinterpret_cast<const double*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = float_to_s16(static_cast<float>(src[k]));
                return;
            }
            case AV_SAMPLE_FMT_DBLP: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const double*>(frame->extended_data[c]);
                        *dst++ = float_to_s16(static_cast<float>(plane[s]));
                    }
                }
                return;
            }
            default:
                std::memset(dst, 0, total * sizeof(int16_t));
                return;
        }
    } else {
        // kEncodingPcmFloat (32-bit IEEE float interleaved)
        const size_t total = static_cast<size_t>(sample_count) * static_cast<size_t>(channels);
        const size_t old_bytes = out.size();
        out.resize(old_bytes + total * sizeof(float));
        auto* dst = reinterpret_cast<float*>(out.data() + old_bytes);
        constexpr float kInvS16 = 1.0f / 32768.0f;
        constexpr float kInvS32 = 1.0f / 2147483648.0f;

        switch (fmt) {
            case AV_SAMPLE_FMT_FLT: {
                const auto* src = reinterpret_cast<const float*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = sanitize_float(src[k]);
                return;
            }
            case AV_SAMPLE_FMT_FLTP: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const float*>(frame->extended_data[c]);
                        *dst++ = sanitize_float(plane[s]);
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_S32: {
                const auto* src = reinterpret_cast<const int32_t*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = static_cast<float>(src[k]) * kInvS32;
                return;
            }
            case AV_SAMPLE_FMT_S32P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const int32_t*>(frame->extended_data[c]);
                        *dst++ = static_cast<float>(plane[s]) * kInvS32;
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_S16: {
                const auto* src = reinterpret_cast<const int16_t*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = static_cast<float>(src[k]) * kInvS16;
                return;
            }
            case AV_SAMPLE_FMT_S16P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const int16_t*>(frame->extended_data[c]);
                        *dst++ = static_cast<float>(plane[s]) * kInvS16;
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_U8: {
                const uint8_t* src = frame->data[0] + static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = (static_cast<float>(src[k]) - 128.0f) / 128.0f;
                return;
            }
            case AV_SAMPLE_FMT_U8P: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const uint8_t* plane = frame->extended_data[c];
                        *dst++ = (static_cast<float>(plane[s]) - 128.0f) / 128.0f;
                    }
                }
                return;
            }
            case AV_SAMPLE_FMT_DBL: {
                const auto* src = reinterpret_cast<const double*>(frame->data[0]) +
                                  static_cast<size_t>(start_sample) * channels;
                for (size_t k = 0; k < total; ++k) dst[k] = sanitize_float(static_cast<float>(src[k]));
                return;
            }
            case AV_SAMPLE_FMT_DBLP: {
                for (int i = 0; i < sample_count; ++i) {
                    const int s = start_sample + i;
                    for (int c = 0; c < channels; ++c) {
                        const auto* plane = reinterpret_cast<const double*>(frame->extended_data[c]);
                        *dst++ = sanitize_float(static_cast<float>(plane[s]));
                    }
                }
                return;
            }
            default:
                std::memset(dst, 0, total * sizeof(float));
                return;
        }
    }
}

struct FfmpegSession {
    std::unique_ptr<FdIoState> io;
    AVFormatContext* fmt = nullptr;
    AVCodecContext* codec = nullptr;
    AVPacket* pkt = nullptr;
    AVFrame* frame = nullptr;
    int stream_idx = -1;

    int64_t duration_us = 0;
    int sample_rate = 0;
    int channels = 0;
    int pcm_encoding = kEncodingPcm16Bit;
    int bytes_per_frame = 4;
    int64_t bitrate = 0;

    // Buffered converted PCM bytes waiting to be sliced out to Java
    std::vector<uint8_t> pending;
    size_t pending_offset = 0;
    int64_t pending_pts_us = 0;

    // Timeline tracking & sample-accurate seek preroll trimming
    int64_t next_pts_us = 0;
    bool has_pts = false;
    int64_t trim_until_us = -1;
    bool input_eof = false;
    bool drained = false;

    ~FfmpegSession() {
        if (frame) av_frame_free(&frame);
        if (pkt) av_packet_free(&pkt);
        if (codec) avcodec_free_context(&codec);
        close_format(fmt);
    }

    void reset_buffers(int64_t target_us) {
        pending.clear();
        pending_offset = 0;
        pending_pts_us = target_us;
        next_pts_us = target_us;
        has_pts = false;
        trim_until_us = (target_us > 0) ? target_us : -1;
        input_eof = false;
        drained = false;
    }

    bool seek_us(int64_t target_us) {
        if (target_us < 0) target_us = 0;
        AVStream* st = fmt->streams[stream_idx];
        int64_t ts = av_rescale_q(target_us, AVRational{1, 1000000}, st->time_base);
        int ret = av_seek_frame(fmt, stream_idx, ts, AVSEEK_FLAG_BACKWARD);
        if (ret < 0 && target_us > 0) {
            // Fallback: seek to start and trim forward to target_us
            ret = av_seek_frame(fmt, stream_idx, 0, AVSEEK_FLAG_BACKWARD);
            if (ret < 0 && fmt->pb) {
                avio_seek(fmt->pb, 0, SEEK_SET);
                ret = 0;
            }
        }
        avcodec_flush_buffers(codec);
        reset_buffers(target_us);
        return ret >= 0;
    }

    int decode_next_frame_into_pending() {
        int consecutive_errors = 0;
        int trimmed_packets = 0;
        AVStream* st = fmt->streams[stream_idx];

        while (true) {
            int ret = avcodec_receive_frame(codec, frame);
            if (ret == 0) {
                consecutive_errors = 0;
                int nb_samples = frame->nb_samples;
                if (nb_samples <= 0) {
                    av_frame_unref(frame);
                    continue;
                }

                int64_t frame_pts_us;
                if (frame->best_effort_timestamp != AV_NOPTS_VALUE) {
                    frame_pts_us = av_rescale_q(
                        frame->best_effort_timestamp, st->time_base, AVRational{1, 1000000});
                    if (frame_pts_us < 0) frame_pts_us = 0;
                    has_pts = true;
                } else if (has_pts) {
                    frame_pts_us = next_pts_us;
                } else {
                    frame_pts_us = 0;
                    has_pts = true;
                }

                int start_sample = 0;
                int emit_samples = nb_samples;
                int64_t emit_pts_us = frame_pts_us;

                if (trim_until_us >= 0) {
                    if (frame_pts_us < trim_until_us) {
                        int64_t diff_us = trim_until_us - frame_pts_us;
                        int64_t skip = (diff_us * static_cast<int64_t>(sample_rate)) / 1000000LL;
                        if (skip >= nb_samples) {
                            next_pts_us = frame_pts_us +
                                          (static_cast<int64_t>(nb_samples) * 1000000LL) / sample_rate;
                            av_frame_unref(frame);
                            if (++trimmed_packets > kMaxTrimPackets) {
                                // Safety valve: stop trimming if timestamps are corrupt/non-monotonic
                                trim_until_us = -1;
                            }
                            continue;
                        }
                        if (skip > 0) {
                            start_sample = static_cast<int>(skip);
                            emit_samples = nb_samples - start_sample;
                            emit_pts_us = trim_until_us;
                        }
                    }
                    trim_until_us = -1;
                }

                pending.clear();
                pending_offset = 0;
                pending_pts_us = emit_pts_us;
                convert_samples_to_interleaved(
                    frame, start_sample, emit_samples, channels, pcm_encoding, pending);
                next_pts_us = emit_pts_us +
                              (static_cast<int64_t>(emit_samples) * 1000000LL) / sample_rate;
                av_frame_unref(frame);
                return 1;
            }

            if (ret == AVERROR_EOF) {
                drained = true;
                return 0;
            }

            if (ret != AVERROR(EAGAIN)) {
                if (++consecutive_errors > kMaxConsecutiveDecodeErrors) {
                    return -1;
                }
            }

            if (input_eof) {
                drained = true;
                return 0;
            }

            // Read next packet belonging to the selected audio stream
            while (true) {
                av_packet_unref(pkt);
                int rret = av_read_frame(fmt, pkt);
                if (rret == AVERROR_EOF) {
                    input_eof = true;
                    avcodec_send_packet(codec, nullptr);
                    break;
                }
                if (rret < 0) {
                    if (++consecutive_errors > kMaxConsecutiveDecodeErrors) {
                        return -1;
                    }
                    continue;
                }
                if (pkt->stream_index != stream_idx) {
                    continue;
                }
                int sret = avcodec_send_packet(codec, pkt);
                av_packet_unref(pkt);
                if (sret == AVERROR(EAGAIN)) {
                    break;
                }
                if (sret < 0) {
                    if (++consecutive_errors > kMaxConsecutiveDecodeErrors) {
                        return -1;
                    }
                    continue;
                }
                break;
            }
        }
    }

    int read_pcm(uint8_t* dst, int max_bytes, int64_t& out_pts_us) {
        if (max_bytes < bytes_per_frame) return -1;
        while (pending_offset >= pending.size()) {
            if (drained) return 0;
            int status = decode_next_frame_into_pending();
            if (status <= 0) return status;
        }

        const int max_slice_bytes = kMaxSliceFrames * bytes_per_frame;
        const int aligned_max = (std::min(max_bytes, max_slice_bytes) / bytes_per_frame) * bytes_per_frame;
        const size_t avail = pending.size() - pending_offset;
        const size_t to_copy = std::min(avail, static_cast<size_t>(std::max(aligned_max, bytes_per_frame)));

        std::memcpy(dst, pending.data() + pending_offset, to_copy);
        out_pts_us = pending_pts_us;

        const int copied_frames = static_cast<int>(to_copy / static_cast<size_t>(bytes_per_frame));
        pending_offset += to_copy;
        pending_pts_us += (static_cast<int64_t>(copied_frames) * 1000000LL) / sample_rate;
        if (pending_offset >= pending.size()) {
            pending.clear();
            pending_offset = 0;
        }
        return static_cast<int>(to_copy);
    }
};

// Safe conversion from raw C string to Java String without invoking NewStringUTF:
// - Valid UTF-8 -> exact UTF-16 code units (handles 4-byte emoji safely)
// - Non-UTF-8 (e.g. legacy GBK/Shift-JIS bytes) -> ISO-8859-1 byte-preserving mapping
//   so Kotlin's CharsetFixer can recover the original encoding just like TagLib.
jstring to_jstring_safe(JNIEnv* env, const char* raw) {
    if (!raw) return env->NewString(nullptr, 0);
    const auto* bytes = reinterpret_cast<const uint8_t*>(raw);
    const size_t len = std::strlen(raw);

    std::vector<jchar> utf16;
    utf16.reserve(len);
    bool valid_utf8 = true;
    size_t i = 0;
    while (i < len) {
        uint8_t c = bytes[i];
        uint32_t cp = 0;
        size_t extra = 0;
        if (c < 0x80) {
            cp = c;
        } else if ((c & 0xE0) == 0xC0) {
            cp = c & 0x1F;
            extra = 1;
        } else if ((c & 0xF0) == 0xE0) {
            cp = c & 0x0F;
            extra = 2;
        } else if ((c & 0xF8) == 0xF0) {
            cp = c & 0x07;
            extra = 3;
        } else {
            valid_utf8 = false;
            break;
        }
        if (i + extra >= len) {
            valid_utf8 = false;
            break;
        }
        for (size_t k = 1; k <= extra; ++k) {
            uint8_t cc = bytes[i + k];
            if ((cc & 0xC0) != 0x80) {
                valid_utf8 = false;
                break;
            }
            cp = (cp << 6) | (cc & 0x3F);
        }
        if (!valid_utf8) break;
        if ((extra == 1 && cp < 0x80) ||
            (extra == 2 && cp < 0x800) ||
            (extra == 3 && cp < 0x10000) ||
            cp > 0x10FFFF ||
            (cp >= 0xD800 && cp <= 0xDFFF)) {
            valid_utf8 = false;
            break;
        }
        if (cp <= 0xFFFF) {
            utf16.push_back(static_cast<jchar>(cp));
        } else {
            cp -= 0x10000;
            utf16.push_back(static_cast<jchar>(0xD800 + (cp >> 10)));
            utf16.push_back(static_cast<jchar>(0xDC00 + (cp & 0x3FF)));
        }
        i += 1 + extra;
    }

    if (!valid_utf8) {
        utf16.clear();
        utf16.reserve(len);
        for (size_t k = 0; k < len; ++k) {
            utf16.push_back(static_cast<jchar>(bytes[k]));
        }
    }
    return env->NewString(utf16.data(), static_cast<jsize>(utf16.size()));
}

void init_ffmpeg_logging() {
    static bool initialized = false;
    if (!initialized) {
        av_log_set_level(AV_LOG_QUIET);
        initialized = true;
    }
}

} // namespace

extern "C" {

JNIEXPORT jlong JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeOpen(
    JNIEnv* env, jobject /*thiz*/, jint fd, jstring filename_hint) {
    init_ffmpeg_logging();
    std::string hint;
    if (filename_hint) {
        const char* chars = env->GetStringUTFChars(filename_hint, nullptr);
        if (chars) {
            hint.assign(chars);
            env->ReleaseStringUTFChars(filename_hint, chars);
        }
    }

    auto session = std::make_unique<FfmpegSession>();
    if (!open_format_from_fd(fd, hint.c_str(), session->io, session->fmt)) {
        return 0;
    }

    const AVCodec* dec = nullptr;
    int stream_idx = av_find_best_stream(session->fmt, AVMEDIA_TYPE_AUDIO, -1, -1, &dec, 0);
    if (stream_idx < 0 || !dec) {
        LOGW("No decodable audio stream found for %s", hint.c_str());
        return 0;
    }

    session->stream_idx = stream_idx;
    AVStream* st = session->fmt->streams[stream_idx];
    session->codec = avcodec_alloc_context3(dec);
    if (!session->codec) return 0;

    if (avcodec_parameters_to_context(session->codec, st->codecpar) < 0) return 0;
    session->codec->pkt_timebase = st->time_base;
    if (avcodec_open2(session->codec, dec, nullptr) < 0) {
        LOGW("avcodec_open2 failed for %s (%s)", hint.c_str(), dec->name);
        return 0;
    }

    int sample_rate = session->codec->sample_rate > 0
                          ? session->codec->sample_rate
                          : st->codecpar->sample_rate;
    int channels = session->codec->ch_layout.nb_channels > 0
                       ? session->codec->ch_layout.nb_channels
                       : st->codecpar->ch_layout.nb_channels;
    if (sample_rate <= 0 || channels <= 0 || channels > kMaxChannels) {
        LOGW("Unsupported audio params sr=%d ch=%d for %s", sample_rate, channels, hint.c_str());
        return 0;
    }

    session->sample_rate = sample_rate;
    session->channels = channels;
    session->pcm_encoding = wants_float_output(session->codec) ? kEncodingPcmFloat : kEncodingPcm16Bit;
    session->bytes_per_frame = channels * (session->pcm_encoding == kEncodingPcmFloat ? 4 : 2);
    session->duration_us = compute_duration_us(session->fmt, stream_idx);
    session->bitrate = st->codecpar->bit_rate > 0 ? st->codecpar->bit_rate : session->fmt->bit_rate;

    session->pkt = av_packet_alloc();
    session->frame = av_frame_alloc();
    if (!session->pkt || !session->frame) return 0;

    return reinterpret_cast<jlong>(session.release());
}

JNIEXPORT void JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeClose(
    JNIEnv* /*env*/, jobject /*thiz*/, jlong handle) {
    if (handle == 0) return;
    delete reinterpret_cast<FfmpegSession*>(handle);
}

JNIEXPORT jlongArray JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeGetInfo(
    JNIEnv* env, jobject /*thiz*/, jlong handle) {
    if (handle == 0) return nullptr;
    auto* s = reinterpret_cast<FfmpegSession*>(handle);
    jlong values[5] = {
        static_cast<jlong>(s->duration_us),
        static_cast<jlong>(s->sample_rate),
        static_cast<jlong>(s->channels),
        static_cast<jlong>(s->pcm_encoding),
        static_cast<jlong>(s->bitrate),
    };
    jlongArray arr = env->NewLongArray(5);
    if (!arr) return nullptr;
    env->SetLongArrayRegion(arr, 0, 5, values);
    return arr;
}

JNIEXPORT jboolean JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeSeekUs(
    JNIEnv* /*env*/, jobject /*thiz*/, jlong handle, jlong position_us) {
    if (handle == 0) return JNI_FALSE;
    auto* s = reinterpret_cast<FfmpegSession*>(handle);
    return s->seek_us(static_cast<int64_t>(position_us)) ? JNI_TRUE : JNI_FALSE;
}

JNIEXPORT jint JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeReadPcm(
    JNIEnv* env, jobject /*thiz*/, jlong handle, jbyteArray out_bytes, jint max_bytes, jlongArray out_pts_us) {
    if (handle == 0 || !out_bytes || max_bytes <= 0) return -1;
    auto* s = reinterpret_cast<FfmpegSession*>(handle);
    jsize arr_len = env->GetArrayLength(out_bytes);
    int limit = std::min(static_cast<int>(arr_len), static_cast<int>(max_bytes));
    if (limit <= 0) return -1;

    std::vector<uint8_t> tmp(static_cast<size_t>(limit));
    int64_t pts_us = 0;
    int n = s->read_pcm(tmp.data(), limit, pts_us);
    if (n > 0) {
        env->SetByteArrayRegion(out_bytes, 0, n, reinterpret_cast<const jbyte*>(tmp.data()));
        if (out_pts_us && env->GetArrayLength(out_pts_us) >= 1) {
            jlong v = static_cast<jlong>(pts_us);
            env->SetLongArrayRegion(out_pts_us, 0, 1, &v);
        }
    }
    return static_cast<jint>(n);
}

JNIEXPORT jobjectArray JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeProbeMetadata(
    JNIEnv* env, jobject /*thiz*/, jint fd, jstring filename_hint) {
    init_ffmpeg_logging();
    std::string hint;
    if (filename_hint) {
        const char* chars = env->GetStringUTFChars(filename_hint, nullptr);
        if (chars) {
            hint.assign(chars);
            env->ReleaseStringUTFChars(filename_hint, chars);
        }
    }

    std::unique_ptr<FdIoState> io;
    AVFormatContext* fmt = nullptr;
    if (!open_format_from_fd(fd, hint.c_str(), io, fmt)) {
        return nullptr;
    }

    int stream_idx = av_find_best_stream(fmt, AVMEDIA_TYPE_AUDIO, -1, -1, nullptr, 0);
    int64_t duration_ms = compute_duration_us(fmt, stream_idx) / 1000LL;
    int64_t bitrate_bps = fmt->bit_rate;
    int sample_rate = 0;
    int channels = 0;
    std::string codec_name;

    if (stream_idx >= 0 && stream_idx < static_cast<int>(fmt->nb_streams)) {
        AVCodecParameters* par = fmt->streams[stream_idx]->codecpar;
        if (par->bit_rate > 0) bitrate_bps = par->bit_rate;
        sample_rate = par->sample_rate;
        channels = par->ch_layout.nb_channels;
        const char* cname = avcodec_get_name(par->codec_id);
        if (cname) codec_name = cname;
    }
    int64_t bitrate_kbps = bitrate_bps > 0 ? (bitrate_bps / 1000LL) : 0;

    std::vector<std::string> items;
    items.push_back(std::to_string(duration_ms));
    items.push_back(std::to_string(bitrate_kbps));
    items.push_back(std::to_string(sample_rate));
    items.push_back(std::to_string(channels));
    items.push_back(codec_name);

    auto append_dict = [&](AVDictionary* dict) {
        if (!dict) return;
        const AVDictionaryEntry* entry = nullptr;
        while ((entry = av_dict_get(dict, "", entry, AV_DICT_IGNORE_SUFFIX)) != nullptr) {
            if (entry->key && entry->value && entry->value[0] != '\0') {
                items.emplace_back(entry->key);
                items.emplace_back(entry->value);
            }
        }
    };
    append_dict(fmt->metadata);
    if (stream_idx >= 0 && stream_idx < static_cast<int>(fmt->nb_streams)) {
        append_dict(fmt->streams[stream_idx]->metadata);
    }

    close_format(fmt);

    jclass string_cls = env->FindClass("java/lang/String");
    if (!string_cls) return nullptr;
    jobjectArray result = env->NewObjectArray(static_cast<jsize>(items.size()), string_cls, nullptr);
    if (!result) return nullptr;
    for (size_t i = 0; i < items.size(); ++i) {
        jstring s = to_jstring_safe(env, items[i].c_str());
        env->SetObjectArrayElement(result, static_cast<jsize>(i), s);
        env->DeleteLocalRef(s);
    }
    return result;
}

JNIEXPORT jbyteArray JNICALL
Java_com_tinyfish_jeekmusic_playback_NativeFfmpegAudio_nativeExtractCover(
    JNIEnv* env, jobject /*thiz*/, jint fd, jstring filename_hint) {
    init_ffmpeg_logging();
    std::string hint;
    if (filename_hint) {
        const char* chars = env->GetStringUTFChars(filename_hint, nullptr);
        if (chars) {
            hint.assign(chars);
            env->ReleaseStringUTFChars(filename_hint, chars);
        }
    }

    std::unique_ptr<FdIoState> io;
    AVFormatContext* fmt = nullptr;
    if (!open_format_from_fd(fd, hint.c_str(), io, fmt)) {
        return nullptr;
    }

    const uint8_t* pic_data = nullptr;
    int pic_size = 0;
    for (unsigned i = 0; i < fmt->nb_streams; ++i) {
        AVStream* st = fmt->streams[i];
        if ((st->disposition & AV_DISPOSITION_ATTACHED_PIC) &&
            st->attached_pic.data && st->attached_pic.size > 0) {
            pic_data = st->attached_pic.data;
            pic_size = st->attached_pic.size;
            // Prefer front cover if comment/title indicates it
            const AVDictionaryEntry* comment = av_dict_get(st->metadata, "comment", nullptr, 0);
            if (comment && comment->value && std::strstr(comment->value, "front") != nullptr) {
                break;
            }
        }
    }

    jbyteArray result = nullptr;
    if (pic_data && pic_size > 0) {
        result = env->NewByteArray(static_cast<jsize>(pic_size));
        if (result) {
            env->SetByteArrayRegion(result, 0, static_cast<jsize>(pic_size),
                                    reinterpret_cast<const jbyte*>(pic_data));
        }
    }

    close_format(fmt);
    return result;
}

} // extern "C"
