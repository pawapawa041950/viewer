using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Viewer.Video.Native;

/// <summary>BGRA の画素を画像ファイル（PNG / JPEG / WebP / BMP）として保存する（FFmpeg のエンコーダーを使う）。</summary>
public static unsafe class NativeImageEncoder
{
    /// <param name="format">"png" / "jpg" / "webp" / "bmp"。</param>
    /// <param name="jpegQuality">1〜100。</param>
    /// <param name="webpQuality">1〜100。</param>
    /// <param name="pngCompression">0〜9。</param>
    public static void Save(byte[] bgra, int width, int height, string path, string format,
        int jpegQuality, int webpQuality, bool webpLossless, int pngCompression)
    {
        NativeFfmpeg.EnsureLoaded();
        var (name, pix) = format switch
        {
            "jpg" => ("mjpeg", AVPixelFormat.AV_PIX_FMT_YUVJ444P),
            "webp" => ("libwebp", AVPixelFormat.AV_PIX_FMT_BGRA),
            "bmp" => ("bmp", AVPixelFormat.AV_PIX_FMT_BGR24),
            _ => ("png", AVPixelFormat.AV_PIX_FMT_RGB24),
        };
        var codec = ffmpeg.avcodec_find_encoder_by_name(name);
        if (codec == null) throw new InvalidOperationException($"{format} 形式では保存できません");

        AVCodecContext* ctx = null;
        AVFrame* frame = null;
        AVPacket* pkt = null;
        SwsContext* sws = null;
        try
        {
            ctx = ffmpeg.avcodec_alloc_context3(codec);
            ctx->width = width;
            ctx->height = height;
            ctx->pix_fmt = pix;
            ctx->time_base = new AVRational { num = 1, den = 25 };
            var inv = CultureInfo.InvariantCulture;
            switch (format)
            {
                case "jpg":
                {
                    // 品質 1〜100 を量子化の粗さ 31〜1 へ（数字が小さいほど高画質）。
                    var q = Math.Clamp((int)Math.Round(31 - (Math.Clamp(jpegQuality, 1, 100) - 1) * 30.0 / 99), 1, 31);
                    ctx->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
                    ctx->global_quality = q * ffmpeg.FF_QP2LAMBDA;
                    ctx->qmin = 1;
                    ctx->color_range = AVColorRange.AVCOL_RANGE_JPEG;
                    break;
                }
                case "webp":
                    ffmpeg.av_opt_set(ctx->priv_data, "lossless", webpLossless ? "1" : "0", 0);
                    ffmpeg.av_opt_set(ctx->priv_data, "quality", Math.Clamp(webpQuality, 1, 100).ToString(inv), 0);
                    break;
                case "bmp":
                    break;
                default:
                    ctx->compression_level = Math.Clamp(pngCompression, 0, 9);
                    break;
            }
            if (ffmpeg.avcodec_open2(ctx, codec, null) < 0) throw new InvalidOperationException("画像のエンコーダーを開けません");

            frame = ffmpeg.av_frame_alloc();
            frame->format = (int)pix;
            frame->width = width;
            frame->height = height;
            frame->quality = ctx->global_quality;
            if (ffmpeg.av_frame_get_buffer(frame, 0) < 0) throw new OutOfMemoryException();

            fixed (byte* src = bgra)
            {
                sws = ffmpeg.sws_getContext(width, height, AVPixelFormat.AV_PIX_FMT_BGRA, width, height, pix,
                    0x10 /* SWS_POINT: same size, colour conversion only */ | 0x2000 /* FULL_CHR_H_INT */ | 0x40000 /* ACCURATE_RND */,
                    null, null, null);
                if (sws == null) throw new InvalidOperationException("画像を変換できません");
                var srcData = new byte_ptrArray4();
                var srcStride = new int_array4();
                srcData[0] = src;
                srcStride[0] = width * 4;
                var dstData = new byte_ptrArray4();
                var dstStride = new int_array4();
                for (uint i = 0; i < 4; i++) { dstData[i] = frame->data[i]; dstStride[i] = frame->linesize[i]; }
                ffmpeg.sws_scale(sws, srcData, srcStride, 0, height, dstData, dstStride);
            }

            pkt = ffmpeg.av_packet_alloc();
            if (ffmpeg.avcodec_send_frame(ctx, frame) < 0) throw new IOException("画像をエンコードできません");
            ffmpeg.avcodec_send_frame(ctx, null);
            if (ffmpeg.avcodec_receive_packet(ctx, pkt) < 0 || pkt->size <= 0) throw new IOException("画像をエンコードできません");
            var bytes = new byte[pkt->size];
            Marshal.Copy((IntPtr)pkt->data, bytes, 0, pkt->size);
            File.WriteAllBytes(path, bytes);
        }
        finally
        {
            if (sws != null) ffmpeg.sws_freeContext(sws);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (ctx != null) ffmpeg.avcodec_free_context(&ctx);
        }
    }
}
