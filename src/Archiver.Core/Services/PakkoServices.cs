using System.Runtime.Versioning;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// The one place a frontend without a DI container (Archiver.Shell, Archiver.CLI) gets its Core
/// services from (T-F261), so every service is built with the same Group Policy — a hand-built
/// composition root per command is how the CLI once shipped a policy-less listing. The tar.exe
/// capability probe runs at most once per instance (T-F85), only when an operation meets a
/// tar-family archive that policy allows (T-F350), and not at all when Group Policy disables
/// tar.exe.
/// </summary>
public sealed class PakkoServices
{
    private readonly Lazy<Task<TarCapabilities>> _tarCapabilities;
    private readonly Sandbox.ArchiveintGate? _gate;

    private PakkoServices(GroupPolicyOptions policy, IArchiveService archiveService, ITarService tarService, Sandbox.ArchiveintGate? gate)
    {
        _gate = gate;
        ArgumentNullException.ThrowIfNull(policy);
        Policy = policy;
        ArchiveService = archiveService;
        TarService = tarService;
        CreationRouter = new ArchiveCreationRouter(archiveService, tarService, policy);
        RecoveryService = new RecoveryService(policy, CreateExtractionRouterAsync);
        // T-F450: the patient probe - Shell and pakko have no window waiting on it.
        _tarCapabilities = new Lazy<Task<TarCapabilities>>(tarService.KnownCapabilitiesAsync);
    }

    /// <summary>The Group Policy every service here was built with.</summary>
    public GroupPolicyOptions Policy { get; }

    /// <summary>The ZIP engine.</summary>
    public IArchiveService ArchiveService { get; }

    /// <summary>The tar.exe engine.</summary>
    public ITarService TarService { get; }

    /// <summary>Archive creation. Only a 7z asks tar.exe anything first (T-F342: whether it has the writer).</summary>
    public IArchiveCreationRouter CreationRouter { get; }

    /// <summary>Repair from PAR2 recovery data (T-F275 step 4); needs no tar.exe probe.</summary>
    public IRecoveryService RecoveryService { get; }

    /// <summary>
    /// Builds the real engines under <paramref name="policy"/>, reading tar-family archives through
    /// one <see cref="Sandbox.ArchiveintGate"/> for this process (T-F470).
    /// </summary>
    public static PakkoServices Create(GroupPolicyOptions policy)
    {
        var gate = new Sandbox.ArchiveintGate(policy);
        return new(policy, new ZipArchiveService(policy), new TarSandboxedService(policy, gate), gate);
    }

    // Test seam: hand-rolled engines, so a test can fail on any tar.exe call.
    internal static PakkoServices Create(GroupPolicyOptions policy, IArchiveService archiveService, ITarService tarService) =>
        new(policy, archiveService, tarService, null);

    /// <summary>Which backend reads tar-family archives in this process, and why (T-F470); decided on first use.</summary>
    public Task<Sandbox.ArchiveintDecision>? GetTarReaderAsync() => _gate?.DecideAsync();

    /// <summary>
    /// T-F576: whether the archive helper creates tar-family archives in this process (its writer's round
    /// trip passed) rather than tar.exe; null without a gate. Decided on first use.
    /// </summary>
    public Task<bool>? GetTarWriterIsHelperAsync() => _gate is null ? null : WriterIsHelperAsync(_gate);

    private static async Task<bool> WriterIsHelperAsync(Sandbox.ArchiveintGate gate) =>
        await gate.WriterAsync(CancellationToken.None).ConfigureAwait(false) is not null;

    /// <summary>
    /// T-F624: whether the archive helper writes bzip2 here, so .NET makes a tar.bz2 around its chunks
    /// (Windows 10's archiveint.dll, zlib only, does not); null without a gate. Decided on first use, by the
    /// rule creation follows.
    /// </summary>
    public Task<bool>? GetHelperWritesBzip2Async() => _gate is null ? null : HelperWritesBzip2Async(_gate);

    private static async Task<bool> HelperWritesBzip2Async(Sandbox.ArchiveintGate gate) =>
        await gate.WriterAsync(CancellationToken.None).ConfigureAwait(false) is { } writer
        && Sandbox.HelperWriter.Writes(writer.Capabilities, ArchiveContainerFormat.TarBz2, SevenZipMethod.Lzma2, System.IO.Compression.CompressionLevel.Optimal);

    /// <summary>What tar.exe can read — probed on first use, then cached.</summary>
    public Task<TarCapabilities> GetTarCapabilitiesAsync() => _tarCapabilities.Value;

    /// <summary>Extraction and testing.</summary>
    public Task<IExtractionRouter> CreateExtractionRouterAsync() =>
        Task.FromResult<IExtractionRouter>(new ExtractionRouter(ArchiveService, TarService, GetTarCapabilitiesAsync, Policy));

    /// <summary>Listing one archive at a time.</summary>
    public Task<IArchiveListingRouter> CreateListingRouterAsync() =>
        Task.FromResult<IArchiveListingRouter>(new ArchiveListingRouter(ArchiveService, TarService, GetTarCapabilitiesAsync, Policy));

    /// <summary>AMSI scanning, wired to the real AMSI provider.</summary>
    [SupportedOSPlatform("windows")]
    public Task<IAntivirusScanService> CreateScanServiceAsync() =>
        Task.FromResult<IAntivirusScanService>(new AntivirusScanService(GetTarCapabilitiesAsync, Policy, _gate));
}
