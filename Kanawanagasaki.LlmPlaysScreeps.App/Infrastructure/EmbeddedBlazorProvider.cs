namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;

public sealed class EmbeddedBlazorProvider
{
    private const string ResourcePrefix = "BlazorWasm/";
    private readonly Assembly _assembly;
    private readonly ConcurrentDictionary<string, byte[]?> _cache = new();
    private readonly Dictionary<string, string> _resourceNameToUrlPath = new();
    private readonly Dictionary<string, string> _urlPathToResourceName = new();

    public EmbeddedBlazorProvider()
    {
        _assembly = Assembly.GetExecutingAssembly();
        BuildResourceMap();
    }

    private void BuildResourceMap()
    {
        foreach (var name in _assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix))
                continue;

            var path = "/" + name[ResourcePrefix.Length..];

            _resourceNameToUrlPath[name] = path;
            _urlPathToResourceName[path] = name;

            Console.WriteLine($"[EmbeddedBlazorProvider] {name} => {path}");
        }

        Console.WriteLine($"[EmbeddedBlazorProvider] Registered {_resourceNameToUrlPath.Count} embedded resources");
    }

    public byte[]? GetFile(string urlPath)
    {
        var normalized = Regex.Replace(urlPath, @"/+", "/").Trim('/');
        string? resourceName;

        if (_urlPathToResourceName.TryGetValue("/" + normalized, out resourceName))
            return GetResourceBytes(resourceName);
        if (_urlPathToResourceName.TryGetValue(normalized, out resourceName))
            return GetResourceBytes(resourceName);

        return null;
    }

    public static string GetMimeType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".js" or ".mjs" => "application/javascript",
            ".json" => "application/json",
            ".wasm" => "application/wasm",
            ".dll" => "application/octet-stream",
            ".pdb" => "application/octet-stream",
            ".dat" => "application/octet-stream",
            ".blat" => "application/octet-stream",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".webp" => "image/webp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".eot" => "application/vnd.ms-fontobject",
            ".otf" => "font/otf",
            ".map" => "application/json",
            ".webmanifest" => "application/manifest+json",
            _ => "application/octet-stream"
        };
    }

    private byte[]? GetResourceBytes(string resourceName)
    {
        return _cache.GetOrAdd(resourceName, name =>
        {
            using var stream = _assembly.GetManifestResourceStream(name);
            if (stream is null)
                return null;

            var bytes = new byte[stream.Length];
            int totalRead = 0;
            while (totalRead < bytes.Length)
            {
                int read = stream.Read(bytes, totalRead, bytes.Length - totalRead);
                if (read == 0)
                    break;
                totalRead += read;
            }
            return bytes;
        });
    }
}
