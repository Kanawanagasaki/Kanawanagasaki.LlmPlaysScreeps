namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

using CefSharp;
using CefSharp.Callback;

public sealed class BlazorResourceHandler : IResourceHandler
{
    private readonly EmbeddedBlazorProvider _provider;
    private byte[]? _data;
    private int _dataOffset;
    private string _mimeType = string.Empty;

    public BlazorResourceHandler(EmbeddedBlazorProvider provider)
    {
        _provider = provider;
    }

    public bool Open(IRequest request, out bool handleRequest, ICallback callback)
    {
        var uri = new Uri(request.Url);
        var path = uri.AbsolutePath;

        if (path == "/")
            path = "/index.html";

        _data = _provider.GetFile(path);
        _dataOffset = 0;

        _mimeType = EmbeddedBlazorProvider.GetMimeType(path);

        if (_data is null)
        {
            Console.WriteLine($"[BlazorResourceHandler] NOT FOUND: {path}");
            handleRequest = true;
            callback.Dispose();
            return false;
        }

        Console.WriteLine($"[BlazorResourceHandler] Serving: {path} ({_data.Length} bytes, {_mimeType})");

        if (1024 * 64 < _data.Length)
        {
            handleRequest = false;
            Task.Run(() =>
            {
                using (callback)
                    callback.Continue();
            });
        }
        else
        {
            handleRequest = true;
            callback.Dispose();
        }

        return true;
    }

    public bool ProcessRequest(IRequest request, ICallback callback)
        => Open(request, out _, callback);

    public void GetResponseHeaders(IResponse response, out long responseLength, out string redirectUrl)
    {
        redirectUrl = string.Empty;

        if (_data is not null)
        {
            response.StatusCode = 200;
            response.StatusText = "OK";
            response.MimeType = _mimeType;
            responseLength = _data.Length;

            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Cache-Control"] = "no-cache";
        }
        else
        {
            response.StatusCode = 404;
            response.StatusText = "Not Found";
            response.MimeType = "text/plain";
            responseLength = 0;
        }
    }

    public bool Skip(long bytesToSkip, out long bytesSkipped, IResourceSkipCallback callback)
    {
        if (_data is null)
        {
            bytesSkipped = -1;
            callback.Dispose();
            return false;
        }

        _dataOffset += (int)Math.Min(bytesToSkip, _data.Length - _dataOffset);
        bytesSkipped = _dataOffset;
        callback.Dispose();
        return true;
    }

    public bool Read(Stream dataOut, out int bytesRead, IResourceReadCallback callback)
    {
        if (_data is null || _data.Length <= _dataOffset)
        {
            bytesRead = 0;
            callback?.Dispose();
            return false;
        }

        var remaining = _data.Length - _dataOffset;
        var toCopy = Math.Min(remaining, (int)dataOut.Length);
        dataOut.Write(_data, _dataOffset, toCopy);
        _dataOffset += toCopy;
        bytesRead = toCopy;
        callback?.Dispose();
        return true;
    }

    public bool ReadResponse(Stream dataOut, out int bytesRead, ICallback callback)
    {
        callback.Dispose();
        return Read(dataOut, out bytesRead, null!);
    }

    public void Cancel()
    {
        _data = null;
    }

    public void Dispose()
    {
        _data = null;
    }
}

public sealed class BlazorSchemeHandlerFactory : ISchemeHandlerFactory
{
    private readonly EmbeddedBlazorProvider _provider;

    public BlazorSchemeHandlerFactory(EmbeddedBlazorProvider provider)
    {
        _provider = provider;
    }

    public IResourceHandler Create(IBrowser browser, IFrame frame, string schemeName, IRequest request)
    {
        return new BlazorResourceHandler(_provider);
    }
}
