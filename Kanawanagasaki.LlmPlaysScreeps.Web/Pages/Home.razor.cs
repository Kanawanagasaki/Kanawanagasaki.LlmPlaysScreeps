namespace Kanawanagasaki.LlmPlaysScreeps.Web.Pages;

using Microsoft.AspNetCore.Components;

public partial class Home : ComponentBase, IDisposable
{
    private CancellationTokenSource _cts = new();
    private int _i = 0;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            while (!_cts.IsCancellationRequested)
            {
                _i++;
                StateHasChanged();
                await Task.Delay(16);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
    }
}
