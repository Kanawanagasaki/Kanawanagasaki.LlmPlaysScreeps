namespace Kanawanagasaki.LlmPlaysScreeps.App;

using System.Diagnostics;
using Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;
using CefSharp;
using CefSharp.OffScreen;

public sealed class VideoCaptureOrchestrator
{
    private const int ViewportWidth = 1920;
    private const int ViewportHeight = 1080;
    private const int TargetFps = 30;
    private const int CaptureDurationSeconds = 10;
    private const int BitRate = 8_000_000;

    private const string BlazorScheme = "blazor";
    private const string BlazorDomain = "app";

    private static volatile bool _cancelled;

    public async Task<int> RunAsync(string? outputPath = null)
    {
        outputPath ??= AppPaths.DefaultOutputPath;

        Console.CancelKeyPress += (sender, e) =>
        {
            e.Cancel = true;
            _cancelled = true;
            Console.WriteLine("[Orchestrator] Ctrl+C received, stopping...");
        };

        var gpuInfo = GpuCapability.Detect();
        Console.WriteLine($"[Orchestrator] GPU detection: {gpuInfo}");

        Console.WriteLine("=== Blazor Video Capture ===");
        Console.WriteLine($"Resolution: {ViewportWidth}x{ViewportHeight}");
        Console.WriteLine($"FPS: {TargetFps}");
        Console.WriteLine($"Duration: {CaptureDurationSeconds}s");
        Console.WriteLine($"Output: {outputPath}");
        Console.WriteLine($"App directory: {AppPaths.AppDirectory}");
        Console.WriteLine($"CEF cache: {AppPaths.CefCachePath}");
        Console.WriteLine($"FFmpeg dir: {AppPaths.FfmpegDirectory}");
        Console.WriteLine($"Rendering: {(gpuInfo.Available ? (gpuInfo.IsHardwareAccelerated ? "GPU-accelerated" : "GPU (WARP)") : "Software")}");
        if (gpuInfo.GpuAdapterName is not null)
            Console.WriteLine($"GPU adapter: {gpuInfo.GpuAdapterName}");
        Console.WriteLine();

        AppPaths.EnsureDirectoriesExist();

        Console.WriteLine("[Orchestrator] Loading embedded Blazor WASM resources...");
        var blazorProvider = new EmbeddedBlazorProvider();

        Console.WriteLine("[Orchestrator] Initializing CefSharp...");

        var cefSettings = ConfigureCefSharp(blazorProvider, gpuInfo);
        if (!Cef.Initialize(cefSettings, performDependencyCheck: true, browserProcessHandler: null))
        {
            if (gpuInfo.Available)
            {
                Console.WriteLine("[Orchestrator] CEF init failed with GPU mode, retrying with software rendering...");
                Cef.Shutdown();

                gpuInfo = new GpuInfo { Available = false, Reason = "CEF init failed with GPU, forced software fallback" };
                cefSettings = ConfigureCefSharp(blazorProvider, gpuInfo);

                if (!Cef.Initialize(cefSettings, performDependencyCheck: true, browserProcessHandler: null))
                {
                    Console.WriteLine("[Orchestrator] ERROR: CefSharp initialization failed even with software rendering!");
                    return 1;
                }
            }
            else
            {
                Console.WriteLine("[Orchestrator] ERROR: CefSharp initialization failed!");
                return 1;
            }
        }

        try
        {
            Console.WriteLine("[Orchestrator] Creating offscreen browser...");
            var browserSettings = new BrowserSettings
            {
                WindowlessFrameRate = TargetFps,
            };

            var browser = new ChromiumWebBrowser($"{BlazorScheme}://{BlazorDomain}/", browserSettings)
            {
                Size = new System.Drawing.Size(ViewportWidth, ViewportHeight)
            };

            Console.WriteLine("[Orchestrator] Waiting for browser to initialize...");
            await WaitForBrowserInitialized(browser);

            if (_cancelled)
                return 2;

            Console.WriteLine("[Orchestrator] Initializing video encoder...");
            using var encoder = new VideoEncoder(outputPath, ViewportWidth, ViewportHeight, TargetFps, BitRate);
            encoder.Start();

            Console.WriteLine("[Orchestrator] Waiting for Blazor WASM runtime to initialize...");
            await WaitForBlazorLoad(browser);

            if (_cancelled)
                return 2;

            if (!encoder.IsReady)
            {
                Console.WriteLine("[Orchestrator] Waiting for FFmpeg to initialize...");
                var initSw = Stopwatch.StartNew();
                while (!encoder.WaitForInitialization(200))
                {
                    Cef.DoMessageLoopWork();

                    if (_cancelled)
                        return 2;

                    if (TimeSpan.FromSeconds(120) < initSw.Elapsed)
                    {
                        Console.WriteLine("[Orchestrator] ERROR: FFmpeg initialization timed out after 120 seconds.");
                        return 1;
                    }
                }

                if (!encoder.IsReady)
                {
                    Console.WriteLine($"[Orchestrator] ERROR: FFmpeg initialization failed: {encoder.InitError?.Message}");
                    return 1;
                }

                Console.WriteLine($"[Orchestrator] FFmpeg ready ({initSw.Elapsed.TotalSeconds:F1}s).");
            }
            else
            {
                Console.WriteLine("[Orchestrator] FFmpeg ready (initialized during Blazor boot).");
            }

            var frameCount = 0;
            var renderHandler = new FrameCapturingRenderHandler
            (
                ViewportWidth,
                ViewportHeight,
                (buffer, width, height) =>
                {
                    encoder.EnqueueFrame(buffer, width, height);
                    Interlocked.Increment(ref frameCount);
                }
            );

            renderHandler.SetBrowserHost(browser.GetBrowser().GetHost());

            browser.RenderHandler = renderHandler;

            var targetFrames = TargetFps * CaptureDurationSeconds;
            var sw = Stopwatch.StartNew();
            var captureDeadline = TimeSpan.FromSeconds(CaptureDurationSeconds);

            Console.WriteLine($"[Orchestrator] Capturing {CaptureDurationSeconds} seconds of video...");
            Console.WriteLine("[Orchestrator] Press Ctrl+C to stop early.");

            var lastReportFrames = 0;
            var lastReportTime = TimeSpan.Zero;

            while (sw.Elapsed < captureDeadline && !_cancelled)
            {
                Cef.DoMessageLoopWork();

                try
                {
                    browser.GetBrowser()?.GetHost()?.Invalidate(PaintElementType.View);
                }
                catch { }

                if (TimeSpan.FromSeconds(1) <= sw.Elapsed - lastReportTime)
                {
                    Console.WriteLine($"[Orchestrator] Captured {frameCount}/{targetFrames} frames ({(double)frameCount / targetFrames * 100:F1}%), elapsed: {sw.Elapsed:mm\\:ss}");
                    lastReportFrames = frameCount;
                    lastReportTime = sw.Elapsed;
                }

                await Task.Delay(10);
            }

            sw.Stop();

            if (_cancelled)
                Console.WriteLine("[Orchestrator] Capture cancelled by user.");
            else
                Console.WriteLine($"[Orchestrator] Capture complete. Total frames: {frameCount}, Time: {sw.Elapsed}");

            Console.WriteLine("[Orchestrator] Finalizing video...");
            encoder.Stop();

            Console.WriteLine("[Orchestrator] Cleaning up browser...");
            browser.Dispose();

            if (File.Exists(outputPath))
            {
                Console.WriteLine();
                Console.WriteLine($"[Orchestrator] Video saved to: {outputPath}");
                Console.WriteLine($"[Orchestrator] File size: {new FileInfo(outputPath).Length / 1024.0 / 1024.0:F2} MB");
            }
            else
            {
                Console.WriteLine("[Orchestrator] WARNING: Output file was not created.");
            }
        }
        finally
        {
            Console.WriteLine("[Orchestrator] Shutting down CefSharp...");
            Cef.Shutdown();
        }

        return 0;
    }

    private static CefSettings ConfigureCefSharp(EmbeddedBlazorProvider blazorProvider, GpuInfo gpuInfo)
    {
        var settings = new CefSettings
        {
            WindowlessRenderingEnabled = true,
            MultiThreadedMessageLoop = false,
            CachePath = AppPaths.CefCachePath,
        };

        settings.RegisterScheme(new CefCustomScheme
        {
            SchemeName = BlazorScheme,
            DomainName = BlazorDomain,
            SchemeHandlerFactory = new BlazorSchemeHandlerFactory(blazorProvider),
            IsSecure = true,
            IsCorsEnabled = true,
            IsCSPBypassing = true,
            IsFetchEnabled = true,
            IsStandard = true,
        });

        if (gpuInfo.Available)
        {
            Console.WriteLine($"[Orchestrator] Configuring CEF for GPU-accelerated compositing ({(gpuInfo.IsHardwareAccelerated ? "hardware" : "WARP")})");

            settings.CefCommandLineArgs.Add("use-gl", "angle");
            settings.CefCommandLineArgs.Add("use-angle", "d3d11");
            settings.CefCommandLineArgs.Add("enable-gpu-compositing", "1");
            settings.CefCommandLineArgs.Add("in-process-gpu", "1");
            settings.CefCommandLineArgs.Add("ignore-gpu-blocklist", "1");
            settings.CefCommandLineArgs.Add("disable-software-rasterizer", "0");
        }
        else
        {
            Console.WriteLine("[Orchestrator] Configuring CEF for software rendering");

            settings.CefCommandLineArgs.Add("disable-gpu", "1");
            settings.CefCommandLineArgs.Add("disable-gpu-compositing", "1");
            settings.CefCommandLineArgs.Add("use-gl", "swiftshader");
            settings.CefCommandLineArgs.Add("in-process-gpu", "1");
            settings.CefCommandLineArgs.Add("disable-features", "VizDisplayCompositor");
        }

        settings.CefCommandLineArgs.Add("enable-begin-frame-scheduling", "1");
        settings.CefCommandLineArgs.Add("disable-extensions", "1");
        settings.CefCommandLineArgs.Add("disable-background-networking", "1");
        settings.CefCommandLineArgs.Add("disable-sync", "1");
        settings.CefCommandLineArgs.Add("disable-translate", "1");
        settings.CefCommandLineArgs.Add("no-proxy-server", "1");
        settings.CefCommandLineArgs.Add("autoplay-policy", "no-user-gesture-required");
        settings.CefCommandLineArgs.Add("off-screen-rendering-enabled", "1");
        settings.CefCommandLineArgs.Add("enable-unveil", "1");
        settings.CefCommandLineArgs.Add("no-sandbox", "1");

        settings.LogSeverity = LogSeverity.Error;

        return settings;
    }

    private static async Task WaitForBrowserInitialized(ChromiumWebBrowser browser)
    {
        if (browser.IsBrowserInitialized)
        {
            Console.WriteLine("[Orchestrator] Browser already initialized.");
            return;
        }

        var tcs = new TaskCompletionSource<bool>();

        browser.BrowserInitialized += (sender, e) =>
        {
            tcs.TrySetResult(true);
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => tcs.TrySetCanceled());

        try
        {
            while (!tcs.Task.IsCompleted)
            {
                Cef.DoMessageLoopWork();
                await Task.Delay(16);
            }

            await tcs.Task;
            Console.WriteLine("[Orchestrator] Browser initialized successfully.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Browser initialization timed out after 60 seconds.");
        }
    }

    private static async Task WaitForBlazorLoad(ChromiumWebBrowser browser)
    {
        Console.WriteLine("[Orchestrator] Waiting for page and resources to load...");

        var phase1Sw = Stopwatch.StartNew();
        while (browser.IsLoading && phase1Sw.Elapsed < TimeSpan.FromSeconds(30) && !_cancelled)
        {
            Cef.DoMessageLoopWork();
            await Task.Delay(50);
        }

        if (_cancelled)
            return;

        Console.WriteLine($"[Orchestrator] Waiting for Blazor runtime...");

        var phase2Sw = Stopwatch.StartNew();
        var maxWait = TimeSpan.FromSeconds(60);
        var checkInterval = TimeSpan.FromMilliseconds(500);
        var lastCheckTime = TimeSpan.Zero;

        while (phase2Sw.Elapsed < maxWait && !_cancelled)
        {
            Cef.DoMessageLoopWork();

            if (checkInterval <= phase2Sw.Elapsed - lastCheckTime)
            {
                lastCheckTime = phase2Sw.Elapsed;

                var evalTask = browser.EvaluateScriptAsync("document.querySelector('#app') !== null && 0 < document.querySelector('#app').children.length");

                var evalTimeout = Stopwatch.StartNew();
                while (!evalTask.IsCompleted && evalTimeout.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Cef.DoMessageLoopWork();
                    await Task.Delay(16);
                }

                if (evalTask.IsCompleted)
                {
                    try
                    {
                        var result = evalTask.Result;
                        if (result.Success && result.Result is bool isLoaded && isLoaded)
                        {
                            Console.WriteLine($"[Orchestrator] Blazor app loaded successfully ({phase2Sw.Elapsed.TotalSeconds:F1}s).");

                            for (var i = 0; i < 30; i++)
                            {
                                Cef.DoMessageLoopWork();
                                await Task.Delay(16);
                            }
                            return;
                        }
                    }
                    catch { }
                }
            }

            await Task.Delay(50);
        }

        if (_cancelled)
            return;

        Console.WriteLine($"[Orchestrator] Warning: Could not confirm Blazor app load after {phase2Sw.Elapsed.TotalSeconds:F0}s, proceeding anyway.");
    }
}
