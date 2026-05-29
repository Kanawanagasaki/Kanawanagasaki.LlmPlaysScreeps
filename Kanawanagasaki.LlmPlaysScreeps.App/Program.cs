using Kanawanagasaki.LlmPlaysScreeps.App;
using Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

var syncContext = new SingleThreadSynchronizationContext();
SynchronizationContext.SetSynchronizationContext(syncContext);

var exitCode = 0;
syncContext.Run(async () =>
{
    exitCode = await new VideoCaptureOrchestrator().RunAsync(0 < args.Length ? args[0] : null);
});

return exitCode;
