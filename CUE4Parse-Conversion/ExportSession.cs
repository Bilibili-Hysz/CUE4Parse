using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.GameTypes.Nascar.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Actor;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.Component.Landscape;
using CUE4Parse.UE4.Assets.Exports.Component.SplineMesh;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Flash;
using CUE4Parse.UE4.Assets.Exports.GeometryCollection;
using CUE4Parse.UE4.Assets.Exports.HairStrands;
using CUE4Parse.UE4.Assets.Exports.Houdini;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Paper2D;
using CUE4Parse.UE4.Assets.Exports.Rig;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.Engine.Animation;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Exporters.Paper2D;
using CUE4Parse_Conversion.Exporters.Custom;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;

namespace CUE4Parse_Conversion;

public interface IExportSession
{
    ExportOptions Options { get; }
    ExportSessionCache Cache { get; }
    bool AttachMaterials { get; }
    DirectoryInfo BaseDirectory { get; }
    Action<StreamingLevelFilterArgs, CancellationToken>? StreamingLevelFilter { get; }
    SemaphoreSlim StreamingLevelFilterLock { get; }
    PbrMaterialDto ResolveMaterial(UMaterialInterface material, EMaterialDepth? depth = null);
    IExportSession Add(UObject export);
    IExportSession Add(ExporterBase exporter);
    [Obsolete("Use ResolveOutputPath(exporter, savePath, ext, nameSuffix) instead. This will be removed in the future.")]
    string ResolveOutputPath(string savePath, string ext, string? nameSuffix = null);
    #pragma warning disable CS0618 // Fall back to the original overload for existing IExportSession implementations
    string ResolveOutputPath(IExporter exporter, string savePath, string ext, string? nameSuffix = null) => ResolveOutputPath(savePath, ext, nameSuffix);
    #pragma warning restore CS0618

    /// <summary>
    /// Optional host-provided format extension. FModel supplies one so the UEFormat
    /// writers can append the FMODEL_* attributes; null preserves official behavior.
    /// Declared on the interface because exporters reach the session through it.
    /// </summary>
    IExportSessionExtension? Extension { get; }

    /// <summary>Stable identity shared by Export Session and FModel Print feedback.</summary>
    string OperationId { get; }

    /// <summary>
    /// Reloads an export that a deferred queue entry only referenced weakly. Upstream
    /// queues a strong exporter per root, so a large pending batch pins every package
    /// graph; this seam lets the fork hold a weak reference plus the identity needed
    /// to reload instead.
    /// </summary>
    Task<UObject> ResolveDeferredExportAsync(
        IFileProvider provider,
        GameFile packageFile,
        int exportIndex,
        CancellationToken cancellationToken);

    /// <summary>
    /// Queues an exporter and returns the canonical instance for its ObjectPath.
    /// FModel's texture projection calls this to share one built ExportFile list
    /// between the preview pass and the later disk write; <see cref="Add(ExporterBase)"/>
    /// discards that canonical instance.
    /// </summary>
    ExporterBase AddOrGet(ExporterBase exporter);
}

public sealed class ExportSession(Action<StreamingLevelFilterArgs, CancellationToken>? streamingLevelFilter = null) : IExportSession, INotifyPropertyChanged, IDisposable
{
    private const int MaxActiveTaskCount = 64;

    /// <summary>
    /// A session that already knows its options, used by the GLTF material path where the
    /// format object is built outside a run. It records the options so <see cref="Cache"/>
    /// and <see cref="Options"/> are usable immediately, but no run is started: the queue,
    /// the base directory and the running flag stay untouched until <see cref="RunAsync"/>.
    /// </summary>
    internal ExportSession(ExportOptions options) : this((Action<StreamingLevelFilterArgs, CancellationToken>?) null)
    {
        _options = options;
        _cache = new ExportSessionCache();
        AttachMaterials = options.MeshFormat is EMeshFormat.Gltf2 or EMeshFormat.USD && options.ExportMaterials;
    }

    public Action<StreamingLevelFilterArgs, CancellationToken>? StreamingLevelFilter { get; } = streamingLevelFilter;
    public SemaphoreSlim StreamingLevelFilterLock { get; } = new(1, 1);

    /// <summary>Optional host-provided mesh-format extension. Null preserves upstream behavior.</summary>
    public IExportSessionExtension? Extension { get; init; }

    /// <summary>Stable identity shared by Export Session and FModel Print feedback.</summary>
    public string OperationId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Maximum active exporters. The scheduler caps the effective value at 64 because
    /// mesh decoding, texture encoding and compression may each own large buffers.
    /// Pending built-in work is represented by lightweight deferred descriptors.
    /// </summary>
    public int MaxDegreeOfParallelism { get; init; } = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));

    private DirectoryInfo? _baseDirectory;
    public DirectoryInfo BaseDirectory => _baseDirectory ?? throw new InvalidOperationException("Session is not currently running.");

    private ExportOptions? _options;
    public ExportOptions Options => _options ?? throw new InvalidOperationException("Session is not currently running.");

    string IExportSession.ResolveOutputPath(string savePath, string ext, string? nameSuffix) => ResolveOutputPath(savePath, ext, nameSuffix);

    // Parsed-material and saved-texture reuse for one run. Adopted from upstream: the GLTF
    // and USD material paths resolve materials through this cache, so it must exist even
    // though our scheduler does not need it. It only lives while the session is running.
    private ExportSessionCache? _cache;
    public ExportSessionCache Cache => _cache ?? throw new InvalidOperationException("Session is not currently running.");

    /// <summary>Whether the current run attaches materials into the exported files.</summary>
    string IExportSession.ResolveOutputPath(IExporter exporter, string savePath, string ext, string? nameSuffix)
    {
        var directory = exporter switch
        {
            RawDataExporter or EmbeddedFilesExporter => Options.Directories.RawDataDirectory,
            JsonPropertiesExporter => Options.Directories.PropertiesDirectory,
            TextureExporter or SpriteExporter or FlipbookExporter => Options.Directories.TextureDirectory,
            _ => Options.Directories.ModelDirectory
        };

        return ResolveOutputPath(savePath, ext, nameSuffix, directory);
    }

    public bool AttachMaterials { get; private set; }

    public PbrMaterialDto ResolveMaterial(UMaterialInterface material, EMaterialDepth? depth = null)
        => Cache.ResolveMaterial(material, depth ?? Options.MaterialDepth);

    private readonly ExportTaskQueue _taskQueue = new();
    private readonly ExportResourceManager _resourceManager = new();
    private readonly object _lifecycleLock = new();
    private readonly AsyncLocal<int> _exporterExecutionDepth = new();

    public int TotalQueued => _taskQueue.OutstandingCount;
    public bool HasQueuedItems => TotalQueued > 0;

    private int _running;
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    private int _disposed;

    /// <summary>
    /// Queues a built-in exporter for an Unreal object. Provider-backed package
    /// exports are held weakly and reloaded by the session resource manager if they
    /// are collected before a worker starts. Use <see cref="Add(ExporterBase)"/> when
    /// the exact in-memory exporter state must remain alive.
    /// </summary>
    public IExportSession Add(UObject export)
    {
        ArgumentNullException.ThrowIfNull(export);
        EnsureSupportedExportType(export);
        AddOrGet(DeferredObjectExporter.TryCreate(export) ?? CreateExporter(export));
        return this;
    }

    private static void EnsureSupportedExportType(UObject export)
    {
        if (export is UTexture
            or UMaterialInterface
            or USkinnedAsset
            or UStaticMesh
            or UHoudiniStaticMesh
            or UIRMesh
            or UGeometryCollection
            or UGroomAsset
            or USkeleton
            or UPoseAsset
            or UAnimationAsset
            or UDNAAsset
            or UWorld
            or UBlueprintGeneratedClass
            or UPaperFlipbook
            or UPaperSprite
            or ALandscapeProxy
            or ULandscapeComponent
            or USplineMeshComponent
            or USwfMovie
            or UWwiseAssetLibraryGroup)
        {
            return;
        }

        // Dead by Daylight tile maps are exporter-supported only for that game.
        if (export is UPaperTileMap tileMap && tileMap.Game is EGame.GAME_DeadByDaylight)
            return;

        if (EmbeddedFilesDto.Supports(export))
            return;

        throw new NotSupportedException($"Could not create exporter for export of type '{export.GetType().Name}'.");
    }

    internal static ExporterBase CreateExporter(UObject export)
    {
        return export switch
        {
            UTexture texture => new TextureExporter(texture),
            UPaperFlipbook flipbook => new FlipbookExporter(flipbook),
            UPaperSprite sprite => new SpriteExporter(sprite),
            UMaterialInterface material => new MaterialExporter(material),
            USkinnedAsset skinnedAsset => new SkinnedAssetExporter(skinnedAsset),
            UStaticMesh staticMesh => new StaticMeshExporter(staticMesh),
            UHoudiniStaticMesh houdiniMesh => new HoudiniStaticMeshExporter(houdiniMesh),
            UIRMesh irMesh => new IRMeshExporter(irMesh),
            UGeometryCollection geometryCollection => new GeometryCollectionExporter(geometryCollection),
            UGroomAsset groom => new GroomExporter(groom),
            // UGroomBindingAsset groomBinding => new GroomBindingExporter(groomBinding),
            USkeleton skeleton => new SkeletonExporter(skeleton),
            UPoseAsset poseAsset => new PoseAssetExporter(poseAsset),
            UAnimationAsset animation => new AnimationExporter(animation),
            UDNAAsset dna => new DnaExporter(dna),
            UWorld world => new WorldExporter(world),
            UBlueprintGeneratedClass blueprint => new BlueprintExporter(blueprint),
            UPaperTileMap map when map.Game is EGame.GAME_DeadByDaylight => new DeadByDaylightMapExporter(map),
            ALandscapeProxy landscape => new LandscapeMeshExporter(landscape),
            ULandscapeComponent landscape => new LandscapeMeshExporter2(landscape),
            USplineMeshComponent spline => new SplineMeshExporter(spline),
            _ when EmbeddedFilesDto.Supports(export) => new EmbeddedFilesExporter(export),
            _ => throw new NotSupportedException($"Could not create exporter for export of type '{export.GetType().Name}'.")
        };
    }

    public IExportSession Add(ExporterBase exporter)
    {
        AddOrGet(exporter);
        return this;
    }

    /// <summary>
    /// Queues an exporter and returns the canonical exporter for its ObjectPath.
    /// Projection callers may receive their supplied exporter as a non-queued view
    /// when that path is already running or completed. A pending deferred descriptor
    /// is promoted to the concrete exporter so projection and the later disk write
    /// can share the same cached output bytes.
    /// </summary>
    public ExporterBase AddOrGet(ExporterBase exporter)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        ThrowIfDisposed();

        var isDependency = IsRunning && _exporterExecutionDepth.Value > 0;
        var canonical = _taskQueue.AddOrGet(exporter, isDependency, out var added, out var promoted);
        canonical.Attach(this);

        if (added)
        {
            SafeOnPropertyChanged(nameof(TotalQueued));
            SafeOnPropertyChanged(nameof(HasQueuedItems));
            canonical.Log.Debug(isDependency ? "Queued export dependency" : "Queued for export");
        }
        else if (promoted)
        {
            canonical.Log.Debug("Promoted deferred export task for output projection");
        }

        return canonical;
    }

    public bool Remove(string objectPath)
    {
        ThrowIfDisposed();
        if (IsRunning || !_taskQueue.Remove(objectPath))
            return false;

        SafeOnPropertyChanged(nameof(TotalQueued));
        SafeOnPropertyChanged(nameof(HasQueuedItems));
        return true;
    }

    public void Clear()
    {
        ThrowIfDisposed();
        if (IsRunning)
            throw new InvalidOperationException("Cannot clear an ExportSession while it is running.");

        ClearQueueCore();
        SafeOnPropertyChanged(nameof(TotalQueued));
        SafeOnPropertyChanged(nameof(HasQueuedItems));
    }

    /// <summary>
    /// Keeps a running session open while a host streams roots into it. The lease
    /// must be opened before <see cref="RunAsync"/> can observe an empty queue and
    /// must be disposed when production is complete. Exporters continue to use the
    /// regular Add methods; this lease owns only producer lifetime.
    /// </summary>
    public IDisposable OpenProducer()
    {
        ThrowIfDisposed();
        return _taskQueue.OpenProducer();
    }

    public async Task<IReadOnlyList<ExportResult>> RunAsync(
        string baseDirectory,
        ExportOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentNullException.ThrowIfNull(options);
        if (MaxDegreeOfParallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxDegreeOfParallelism), "Export parallelism must be at least one.");

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();
            if (IsRunning)
                throw new InvalidOperationException("Session is already running.");

            _baseDirectory = new DirectoryInfo(baseDirectory);
            _options = options;
            _cache = new ExportSessionCache();
            AttachMaterials = options.MeshFormat is EMeshFormat.Gltf2 or EMeshFormat.USD && options.ExportMaterials;
            _taskQueue.BeginRun();
            Volatile.Write(ref _running, 1);
        }

        var results = new ConcurrentQueue<ExportResult>();
        var completed = 0;
        try
        {
            SafeOnPropertyChanged(nameof(IsRunning));

            var workerCount = Math.Min(MaxActiveTaskCount, MaxDegreeOfParallelism);
            var workers = new Task[workerCount];
            for (var workerIndex = 0; workerIndex < workers.Length; workerIndex++)
            {
                // Exporter conversion performs substantial synchronous work before
                // its first asynchronous file write. Starting workers on the pool is
                // required so a streaming host can continue producing queue roots.
                workers[workerIndex] = Task.Run(() => WorkerAsync(ct), CancellationToken.None);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            var stillQueued = TotalQueued;
            var count = Volatile.Read(ref completed);

            try
            {
                _taskQueue.EndRunAndClear();
                _resourceManager.Clear();
            }
            finally
            {
                // Reset state before invoking host callbacks. A broken UI/progress
                // subscriber must never leave active options, paths or queue roots.
                _options = null;
                _baseDirectory = null;
                AttachMaterials = false;
                _cache?.Clear();
                _cache = null;
                Volatile.Write(ref _running, 0);

                SafeOnPropertyChanged(nameof(TotalQueued));
                SafeOnPropertyChanged(nameof(HasQueuedItems));
                SafeOnPropertyChanged(nameof(IsRunning));
                SafeReport(progress, new ExportProgress(count, count + stillQueued));
            }
        }

        return [.. results];

        async Task WorkerAsync(CancellationToken token)
        {
            while (await _taskQueue.DequeueAsync(token).ConfigureAwait(false) is { } lease)
            {
                ExportResult? result = null;
                var previousDepth = _exporterExecutionDepth.Value;
                _exporterExecutionDepth.Value = previousDepth + 1;
                try
                {
                    result = await lease.Exporter.ExportAsync(token).ConfigureAwait(false);
                    results.Enqueue(result);
                }
                finally
                {
                    _exporterExecutionDepth.Value = previousDepth;
                    var stillQueued = _taskQueue.Complete(lease);
                    SafeOnPropertyChanged(nameof(TotalQueued));
                    SafeOnPropertyChanged(nameof(HasQueuedItems));

                    if (result is not null)
                    {
                        var count = Interlocked.Increment(ref completed);
                        SafeReport(progress, new ExportProgress(count, count + stillQueued, result));
                    }
                }
            }
        }
    }

    public Task<UObject> ResolveDeferredExportAsync(
        IFileProvider provider,
        GameFile packageFile,
        int exportIndex,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _resourceManager.ResolveExportAsync(provider, packageFile, exportIndex, cancellationToken);
    }

    internal string ResolveOutputPath(string savePath, string ext, string? nameSuffix = null, string? directory = null)
    {
        ThrowIfDisposed();
        var root = directory == null ? BaseDirectory.FullName : Path.GetFullPath(directory);
        var fullPath = Path.GetFullPath(Path.Combine(root, savePath) + nameSuffix + (string.IsNullOrEmpty(ext) ? "" : "." + ext.ToLowerInvariant()));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Export path escapes the output directory: {fullPath}");

        var dir = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException($"Cannot determine directory for path: {fullPath}");
        Directory.CreateDirectory(dir);
        return fullPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void ClearQueueCore()
    {
        _taskQueue.Clear();
        _resourceManager.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ExportSession));
    }

    private void SafeOnPropertyChanged([CallerMemberName] string? name = null)
    {
        try
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "ExportSession PropertyChanged subscriber failed for {PropertyName}", name);
        }
    }

    private static void SafeReport(IProgress<ExportProgress>? progress, ExportProgress value)
    {
        if (progress is null) return;
        try
        {
            progress.Report(value);
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "ExportSession progress subscriber failed");
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (IsRunning)
                throw new InvalidOperationException("Cannot dispose an ExportSession while it is running.");

            Volatile.Write(ref _disposed, 1);
            _taskQueue.Dispose();
            _resourceManager.Clear();
        }

        _options = null;
        _baseDirectory = null;
        PropertyChanged = null;
        StreamingLevelFilterLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
