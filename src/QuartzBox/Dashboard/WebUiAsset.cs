namespace QuartzBox;

using System.IO.Compression;

/// <summary>
/// 内嵌的单文件前端资源。抽成接口是为了让端点逻辑可以被测试替换成假数据。
/// </summary>
internal interface IWebUiAsset
{
    /// <summary>程序集里是否存在前端资源。</summary>
    bool Exists { get; }

    /// <summary>gzip 压缩后的页面字节。</summary>
    ReadOnlyMemory<byte> Gzip { get; }

    /// <summary>解压后的页面字节。</summary>
    ReadOnlyMemory<byte> Plain { get; }

    /// <summary>资源版本标识，用于构造 ETag。</summary>
    string Version { get; }
}

/// <summary>
/// 从程序集读取 <c>WebUI/index.html.gz</c>（由 <c>web/</c> 的 <c>npm run build</c> 生成）。
/// </summary>
internal sealed class EmbeddedWebUiAsset : IWebUiAsset
{
    /// <summary>嵌入资源名，与 <c>QuartzBox.csproj</c> 的 LogicalName 一致。</summary>
    internal const string ResourceName = "QuartzBox.WebUI.index.html.gz";

    private readonly Lazy<ReadOnlyMemory<byte>> gzip;
    private readonly Lazy<ReadOnlyMemory<byte>> plain;

    public EmbeddedWebUiAsset()
    {
        var assembly = typeof(EmbeddedWebUiAsset).Assembly;

        gzip = new Lazy<ReadOnlyMemory<byte>>(() => Read(assembly), LazyThreadSafetyMode.ExecutionAndPublication);
        plain = new Lazy<ReadOnlyMemory<byte>>(() => Decompress(gzip.Value), LazyThreadSafetyMode.ExecutionAndPublication);
        Version = assembly.ManifestModule.ModuleVersionId.ToString("N");
    }

    public bool Exists => !gzip.Value.IsEmpty;

    public ReadOnlyMemory<byte> Gzip => gzip.Value;

    public ReadOnlyMemory<byte> Plain => plain.Value;

    public string Version { get; }

    private static ReadOnlyMemory<byte> Read(System.Reflection.Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        using var buffer = new MemoryStream((int) stream.Length);
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static ReadOnlyMemory<byte> Decompress(ReadOnlyMemory<byte> compressed)
    {
        if (compressed.IsEmpty)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        using var source = new MemoryStream(compressed.ToArray(), writable: false);
        using var gunzip = new GZipStream(source, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gunzip.CopyTo(buffer);
        return buffer.ToArray();
    }
}
