namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using FFmpeg.AutoGen;

public sealed unsafe class VideoEncoder : IDisposable
{
    private readonly string _outputPath;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitRate;

    private AVCodec* _codec;
    private AVCodecContext* _codecContext;
    private AVFormatContext* _formatContext;
    private AVStream* _videoStream;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private SwsContext* _swsContext;

    private readonly System.Buffers.ArrayPool<byte> _framePool;
    private readonly Channel<byte[]> _frameChannel;
    private readonly Thread _encoderThread;
    private volatile bool _stopped;

    private readonly ManualResetEventSlim _initialized = new();
    private volatile Exception? _initError;

    private long _frameIndex;

    public VideoEncoder(string outputPath, int width, int height, int fps = 30, int bitRate = 5_000_000)
    {
        _outputPath = outputPath;
        _width = width;
        _height = height;
        _fps = fps;
        _bitRate = bitRate;

        _framePool = System.Buffers.ArrayPool<byte>.Create(width * height * 4, 100);

        _frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(60)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false,
        });

        _encoderThread = new Thread(EncoderThreadProc)
        {
            Name = "FFmpeg-Encoder",
            IsBackground = true
        };
    }

    public void EnqueueFrame(IntPtr buffer, int width, int height)
    {
        if (_stopped)
            return;

        var copy = _framePool.Rent(_width * _height * 4);

        var srcSpan = new ReadOnlySpan<byte>(buffer.ToPointer(), width * height * 4);

        if (width == _width && height == _height)
            srcSpan.CopyTo(copy);
        else
        {
            var xRatio = (double)width / _width;
            var yRatio = (double)height / _height;

            for (var y = 0; y < _height; y++)
            {
                var srcY = (int)(y * yRatio);
                var srcRowOffset = srcY * width * 4;
                var dstRowOffset = y * _width * 4;

                for (var x = 0; x < _width; x++)
                {
                    var srcX = (int)(x * xRatio);
                    var srcIdx = srcRowOffset + (srcX * 4);
                    var dstIdx = dstRowOffset + (x * 4);

                    copy[dstIdx] = srcSpan[srcIdx];         // B
                    copy[dstIdx + 1] = srcSpan[srcIdx + 1]; // G
                    copy[dstIdx + 2] = srcSpan[srcIdx + 2]; // R
                    copy[dstIdx + 3] = srcSpan[srcIdx + 3]; // A
                }
            }
        }

        while (!_frameChannel.Writer.TryWrite(copy))
        {
            if (_frameChannel.Reader.TryRead(out var droppedBuffer))
                _framePool.Return(droppedBuffer);
        }
    }

    public bool WaitForInitialization(int millisecondsTimeout)
        => _initialized.Wait(millisecondsTimeout);

    public bool IsReady
        => _initialized.IsSet && _initError == null;

    public Exception? InitError
        => _initError;

    public void Stop()
    {
        if (_stopped)
            return;

        _stopped = true;
        _frameChannel.Writer.TryComplete();

        _encoderThread.Join(TimeSpan.FromSeconds(30));
    }

    public void Start()
    {
        _encoderThread.Start();
    }

    private void EncoderThreadProc()
    {
        try
        {
            InitializeFFmpeg();
        }
        catch (Exception ex)
        {
            _initError = ex;
            _initialized.Set();
            Console.WriteLine($"[VideoEncoder] Initialization error: {ex.Message}");
            Console.WriteLine($"[VideoEncoder] StackTrace: {ex.StackTrace}");
            return;
        }

        _initialized.Set();

        try
        {
            EncodeLoop();
            FlushEncoder();
            WriteTrailer();
            Console.WriteLine($"[VideoEncoder] Video saved to: {_outputPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VideoEncoder] Encoding error: {ex.Message}");
            Console.WriteLine($"[VideoEncoder] StackTrace: {ex.StackTrace}");
        }
        finally
        {
            CleanupFFmpeg();
        }
    }

    private void InitializeFFmpeg()
    {
        Console.WriteLine("[VideoEncoder] Initializing FFmpeg...");

        ConfigureFFmpegLibraryPath();

        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);

        _codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
        if (_codec is null)
            throw new InvalidOperationException("H.264 codec not found. Make sure libx264 is installed.");

        _codecContext = ffmpeg.avcodec_alloc_context3(_codec);
        if (_codecContext is null)
            throw new InvalidOperationException("Could not allocate video codec context.");

        _codecContext->bit_rate = _bitRate;
        _codecContext->width = _width;
        _codecContext->height = _height;
        _codecContext->time_base = new AVRational { num = 1, den = _fps };
        _codecContext->framerate = new AVRational { num = _fps, den = 1 };
        _codecContext->gop_size = _fps;
        _codecContext->max_b_frames = 2;
        _codecContext->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;

        ffmpeg.av_opt_set(_codecContext->priv_data, "preset", "fast", 0);
        ffmpeg.av_opt_set(_codecContext->priv_data, "tune", "zerolatency", 0);
        ffmpeg.av_opt_set(_codecContext->priv_data, "crf", "23", 0);

        var ret = ffmpeg.avcodec_open2(_codecContext, _codec, null);
        if (ret < 0)
            throw new InvalidOperationException($"Could not open codec: {GetFFmpegError(ret)}");

        var formatContextPtr = _formatContext;
        ffmpeg.avformat_alloc_output_context2(&formatContextPtr, null, null, _outputPath);
        _formatContext = formatContextPtr;

        if (_formatContext is null)
            throw new InvalidOperationException("Could not allocate output format context.");

        _videoStream = ffmpeg.avformat_new_stream(_formatContext, _codec);
        if (_videoStream is null)
            throw new InvalidOperationException("Could not create video stream.");

        _videoStream->id = (int)_formatContext->nb_streams - 1;
        ret = ffmpeg.avcodec_parameters_from_context(_videoStream->codecpar, _codecContext);
        if (ret < 0)
            throw new InvalidOperationException($"Could not copy codec parameters: {GetFFmpegError(ret)}");

        _videoStream->time_base = _codecContext->time_base;

        if ((_formatContext->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
        {
            ret = ffmpeg.avio_open(&_formatContext->pb, _outputPath, ffmpeg.AVIO_FLAG_WRITE);
            if (ret < 0)
                throw new InvalidOperationException($"Could not open output file: {GetFFmpegError(ret)}");
        }

        ret = ffmpeg.avformat_write_header(_formatContext, null);
        if (ret < 0)
            throw new InvalidOperationException($"Could not write header: {GetFFmpegError(ret)}");

        _frame = ffmpeg.av_frame_alloc();
        if (_frame is null)
            throw new InvalidOperationException("Could not allocate video frame.");

        _frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        _frame->width = _width;
        _frame->height = _height;

        ret = ffmpeg.av_frame_get_buffer(_frame, 0);
        if (ret < 0)
            throw new InvalidOperationException($"Could not allocate frame buffer: {GetFFmpegError(ret)}");

        _packet = ffmpeg.av_packet_alloc();
        if (_packet is null)
            throw new InvalidOperationException("Could not allocate packet.");

        _swsContext = ffmpeg.sws_getContext(
            _width, _height, AVPixelFormat.AV_PIX_FMT_BGRA,
            _width, _height, AVPixelFormat.AV_PIX_FMT_YUV420P,
            (int)SwsFlags.SWS_BILINEAR, null, null, null);

        if (_swsContext is null)
            throw new InvalidOperationException("Could not initialize SWS context for pixel format conversion.");

        _frameIndex = 0;
        Console.WriteLine("[VideoEncoder] FFmpeg initialized successfully.");
    }

    private void EncodeLoop()
    {
        Console.WriteLine("[VideoEncoder] Encoding loop started.");

        foreach (var bgraBuffer in _frameChannel.Reader.ReadAllAsync().ToBlockingEnumerable())
        {
            EncodeFrame(bgraBuffer);
            _framePool.Return(bgraBuffer);
        }

        Console.WriteLine("[VideoEncoder] Encoding loop finished.");
    }

    private void EncodeFrame(byte[] bgraBuffer)
    {
        var ret = ffmpeg.av_frame_make_writable(_frame);
        if (ret < 0)
        {
            Console.WriteLine($"[VideoEncoder] Could not make frame writable: {GetFFmpegError(ret)}");
            return;
        }

        var srcData = new byte*[1];
        var srcStride = new int[1];
        srcStride[0] = _width * 4;

        fixed (byte* pBuffer = bgraBuffer)
        {
            srcData[0] = pBuffer;

            ffmpeg.sws_scale(
                _swsContext,
                srcData, srcStride,
                0, _height,
                _frame->data, _frame->linesize);
        }

        _frame->pts = _frameIndex++;

        ret = ffmpeg.avcodec_send_frame(_codecContext, _frame);
        if (ret < 0)
        {
            Console.WriteLine($"[VideoEncoder] Error sending frame: {GetFFmpegError(ret)}");
            return;
        }

        while (0 <= ret)
        {
            ret = ffmpeg.avcodec_receive_packet(_codecContext, _packet);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                break;
            if (ret < 0)
            {
                Console.WriteLine($"[VideoEncoder] Error receiving packet: {GetFFmpegError(ret)}");
                return;
            }

            ffmpeg.av_packet_rescale_ts(_packet, _codecContext->time_base, _videoStream->time_base);
            _packet->stream_index = _videoStream->index;

            ret = ffmpeg.av_interleaved_write_frame(_formatContext, _packet);
            if (ret < 0)
            {
                Console.WriteLine($"[VideoEncoder] Error writing frame: {GetFFmpegError(ret)}");
                return;
            }

            ffmpeg.av_packet_unref(_packet);
        }
    }

    private void FlushEncoder()
    {
        Console.WriteLine("[VideoEncoder] Flushing encoder...");

        ffmpeg.avcodec_send_frame(_codecContext, null);

        var ret = 0;
        while (0 <= ret)
        {
            ret = ffmpeg.avcodec_receive_packet(_codecContext, _packet);
            if (ret == ffmpeg.AVERROR_EOF)
                break;
            if (ret < 0)
            {
                Console.WriteLine($"[VideoEncoder] Error flushing: {GetFFmpegError(ret)}");
                break;
            }

            ffmpeg.av_packet_rescale_ts(_packet, _codecContext->time_base, _videoStream->time_base);
            _packet->stream_index = _videoStream->index;

            ret = ffmpeg.av_interleaved_write_frame(_formatContext, _packet);
            ffmpeg.av_packet_unref(_packet);
        }
    }

    private void WriteTrailer()
    {
        if (_formatContext is not null)
        {
            var ret = ffmpeg.av_write_trailer(_formatContext);
            if (ret < 0)
                Console.WriteLine($"[VideoEncoder] Error writing trailer: {GetFFmpegError(ret)}");
        }
    }

    private void CleanupFFmpeg()
    {
        Console.WriteLine("[VideoEncoder] Cleaning up FFmpeg resources...");

        if (_swsContext is not null)
        {
            ffmpeg.sws_freeContext(_swsContext);
            _swsContext = null;
        }

        if (_frame is not null)
        {
            AVFrame* framePtr = _frame;
            ffmpeg.av_frame_free(&framePtr);
            _frame = null;
        }

        if (_packet is not null)
        {
            AVPacket* packetPtr = _packet;
            ffmpeg.av_packet_free(&packetPtr);
            _packet = null;
        }

        if (_codecContext is not null)
        {
            AVCodecContext* codecCtxPtr = _codecContext;
            ffmpeg.avcodec_free_context(&codecCtxPtr);
            _codecContext = null;
        }

        if (_formatContext is not null)
        {
            if ((_formatContext->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                ffmpeg.avio_closep(&_formatContext->pb);
            }

            AVFormatContext* fmtCtxPtr = _formatContext;
            ffmpeg.avformat_free_context(fmtCtxPtr);
            _formatContext = null;
        }
    }

    private static string GetFFmpegError(int error)
    {
        const int bufferSize = 1024;
        var buffer = stackalloc byte[bufferSize];
        ffmpeg.av_strerror(error, buffer, (ulong)bufferSize);
        return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? $"Unknown error: {error}";
    }

    private static void ConfigureFFmpegLibraryPath()
    {
        var dir = AppPaths.FfmpegDirectory;
        if (Directory.Exists(dir) && TrySetRootPath(dir))
        {
            Console.WriteLine($"[VideoEncoder] FFmpeg libraries found at: {dir}");
            return;
        }

        if (DownloadFFmpegSharedLibs(dir))
        {
            ffmpeg.RootPath = dir;
            Console.WriteLine($"[VideoEncoder] FFmpeg libraries downloaded to: {dir}");
            return;
        }

        Console.WriteLine("[VideoEncoder] WARNING: Could not locate or download FFmpeg shared libraries.");
        Console.WriteLine("[VideoEncoder] Please download FFmpeg shared builds from https://github.com/BtbN/FFmpeg-Builds");
        Console.WriteLine($"[VideoEncoder] and extract avcodec-60.dll, avformat-60.dll, avutil-58.dll, swresample-4.dll, swscale-7.dll to: {dir}");
    }

    private static bool TrySetRootPath(string? dir)
    {
        try
        {
            ffmpeg.RootPath = dir;
            ffmpeg.av_version_info();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool DownloadFFmpegSharedLibs(string targetDir)
    {
        try
        {
            Console.WriteLine("[VideoEncoder] Downloading FFmpeg shared libraries...");
            Console.WriteLine("[VideoEncoder] Source: https://github.com/BtbN/FFmpeg-Builds");

            Directory.CreateDirectory(targetDir);

            var downloadUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl-shared.zip";
            var zipPath = Path.Combine(targetDir, "ffmpeg.zip");

            Console.WriteLine($"[VideoEncoder] Downloading: {downloadUrl}");

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMinutes(5);

                using var response = client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).Result;
                response.EnsureSuccessStatusCode();

                using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                response.Content.CopyToAsync(fs).Wait();
            }

            Console.WriteLine("[VideoEncoder] Extracting FFmpeg shared libraries...");

            ZipFile.ExtractToDirectory(zipPath, targetDir, true);

            var binDir = Directory.GetDirectories(targetDir, "bin", SearchOption.AllDirectories).FirstOrDefault();
            if (binDir is not null)
            {
                foreach (var file in Directory.GetFiles(binDir, "*.dll"))
                {
                    var dest = Path.Combine(targetDir, Path.GetFileName(file));
                    File.Move(file, dest);
                }
            }

            try
            {
                File.Delete(zipPath);
            }
            catch { }

            Console.WriteLine("[VideoEncoder] FFmpeg shared libraries downloaded and extracted successfully.");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VideoEncoder] Failed to download FFmpeg: {ex.Message}");
            try
            {
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, true);
            }
            catch { }
            return false;
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
