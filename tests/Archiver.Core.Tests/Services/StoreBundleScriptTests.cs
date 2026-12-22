using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F646: scripts/StoreBundle.ps1 puts a file fetched over plain http on the project's own download page, so each way
// it may be the wrong file is refused and leaves what is there alone. The delivery service itself is not called here.
public sealed class StoreBundleScriptTests : IDisposable
{
    private const string Publisher = "CN=EF3EC84C-8287-4FC3-BB4F-FCCEBA116BCE";
    private static readonly string RepoRoot = FindRepoRoot();
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("PakkoStoreBundle");

    public void Dispose() => _temp.Delete(recursive: true);

    // --- The catalogue ---

    [Theory]
    [InlineData("", "1.14.1.0")]
    [InlineData("1.13.1.0", "1.13.1.0")]
    public void ThePackage_IsTheNewestOrTheOneAskedFor(string asked, string expected)
    {
        (int exitCode, string output) = Run($"(Select-StorePackage {Catalogue()} '{asked}').Version.ToString()");

        exitCode.Should().Be(0, output);
        output.Trim().Should().Be(expected);
    }

    [Theory]
    [InlineData("1.15.0.0", "SHA256", "PavloRybchenko.Pakko", "lists no bundle")]
    [InlineData("", "MD5", "PavloRybchenko.Pakko", "not SHA256")]
    [InlineData("", "SHA256", "Somebody.Pakko", "lists no bundle")]
    public void APackageTheCatalogueDoesNotDescribe_IsRefused(string asked, string algorithm, string name, string reason) =>
        ShouldRefuse($"Select-StorePackage {Catalogue(algorithm, name)} '{asked}'", reason);

    [Fact]
    public void TheUpdate_IsTheOneOfThatVersion()
    {
        static string Update(int id, string guid, string version) =>
            $"<UpdateInfo><ID>{id}</ID><Xml>&lt;UpdateIdentity UpdateID=\"{guid}\" RevisionNumber=\"{id}\" /&gt;&lt;AppxMetadata PackageMoniker=\"PavloRybchenko.Pakko_{version}_neutral_~_x\" /&gt;</Xml></UpdateInfo>";
        string answer = "<r><NewUpdates>" + Update(1, "11111111-1111-1111-1111-111111111111", "1.13.1.0")
            + "<UpdateInfo><ID>9</ID></UpdateInfo>" + Update(2, "22222222-2222-2222-2222-222222222222", "1.14.1.0") + "</NewUpdates></r>";

        (int exitCode, string output) = Run($"$u = Find-DeliveryUpdate ([xml]'{answer}') 'PavloRybchenko.Pakko_1.14.1.0_neutral_~_x'; \"$($u.Id) $($u.Revision)\"");

        exitCode.Should().Be(0, output);
        output.Trim().Should().Be("22222222-2222-2222-2222-222222222222 2");
    }

    // --- The signature ---

    [Theory]
    [InlineData("HashMismatch", Publisher, "signature is not valid")]
    [InlineData("NotSigned", Publisher, "signature is not valid")]
    [InlineData("Valid", "CN=Somebody", "signed for CN=Somebody")]
    // Trusted on this PC and named as ours, yet not Microsoft's: what the project's own bundle is.
    [InlineData("Valid", Publisher, "not signed by the Microsoft Store")]
    public void ASignatureThatIsNotTheStores_IsRefused(string status, string subject, string reason)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3"), new Oid("1.3.6.1.4.1.311.76.3.1")], critical: false));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        string cer = Path.Combine(_temp.FullName, "signer.cer");
        File.WriteAllBytes(cer, certificate.Export(X509ContentType.Cert));

        ShouldRefuse($"Assert-StoreSignature '{status}' ([Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile('{cer}'))", reason);
    }

    // The certificates of the real 1.14.1.0: without them, a check that refuses everything would pass every test here.
    [Fact]
    public void TheStoresOwnSignature_IsTaken()
    {
        (int exitCode, string output) = Run($"{StoreCertificates} Assert-StoreSignature 'Valid' $certificates[0] $certificates");

        exitCode.Should().Be(0, output);
    }

    [Theory]
    [InlineData("MicrosoftRootThumbprint", "0000")]
    [InlineData("StoreSigningUsage", "1.3.6.1.4.1.311.76.3.99")]
    public void TheStoresSignature_UnderAnotherRootOrForAnotherUse_IsRefused(string expected, string value) =>
        ShouldRefuse($"{StoreCertificates} $script:{expected} = '{value}'; Assert-StoreSignature 'Valid' $certificates[0] $certificates", "not signed by the Microsoft Store");

    // --- The bundle's identity ---

    [Fact]
    public void ThePakkoBundle_OfThatVersion_IsTaken()
    {
        (int exitCode, string output) = Run($"Assert-StoreBundleIdentity '{Bundle()}' '1.14.1.0'");

        exitCode.Should().Be(0, output);
    }

    [Theory]
    [InlineData("Somebody.Pakko", Publisher, "1.14.1.0", "The bundle is Somebody.Pakko")]
    [InlineData("PavloRybchenko.Pakko", "CN=Pakko Dev", "1.14.1.0", "of CN=Pakko Dev")]
    [InlineData("PavloRybchenko.Pakko", Publisher, "1.13.1.0", "is version 1.13.1.0")]
    [InlineData(null, null, null, "not an app bundle")]
    public void AnotherBundle_IsRefused(string? name, string? publisher, string? version, string reason) =>
        ShouldRefuse($"Assert-StoreBundleIdentity '{Bundle(name, publisher, version)}' '1.14.1.0'", reason);

    // --- The service's answers ---

    // Each answer opens the next: the app is offered only once the updates before it are named.
    [Fact]
    public void TheFilesAddress_IsFoundInALaterRound()
    {
        const string Service = """
            $script:rounds = 0
            function Invoke-DeliveryService([string] $Address, [string] $Action, [string] $Body) {
                if ($Action -eq 'GetCookie') { return [xml]'<r><Expiration>e</Expiration><EncryptedData>d</EncryptedData></r>' }
                if ($Action -eq 'GetExtendedUpdateInfo2') { return [xml]'<r><FileLocation><Url>http://h/one</Url></FileLocation><FileLocation><Url>http://h/two</Url></FileLocation></r>' }
                $script:rounds++
                if ($Body -notlike '*<int>7</int>*') { return [xml]'<r><NewUpdates><UpdateInfo><ID>7</ID></UpdateInfo></NewUpdates></r>' }
                return [xml]'<r><NewUpdates><UpdateInfo><ID>8</ID><Xml>&lt;UpdateIdentity UpdateID="22222222-2222-2222-2222-222222222222" RevisionNumber="1" /&gt;&lt;AppxMetadata PackageMoniker="p" /&gt;</Xml></UpdateInfo></NewUpdates></r>'
            }
            """;

        (int exitCode, string output) = Run($"{Service}\n$a = Get-StoreFileAddress ([pscustomobject]@{{ FullName = 'p'; Category = [guid]::Empty }}); \"$script:rounds $a\"");

        exitCode.Should().Be(0, output);
        output.Trim().Should().Be("2 http://h/one http://h/two");
    }

    // --- The download: whatever is refused, the bundle already there stays ---

    [Theory]
    [InlineData("hash", "SHA-256 is")]
    [InlineData("signature", "signature is not valid")]
    [InlineData("size", "No file of")]
    [InlineData("missing", "404")]
    public async Task ADownloadThatFails_LeavesTheOldBundle(string fault, string reason)
    {
        string source = Bundle();
        byte[] served = await File.ReadAllBytesAsync(source);
        string target = Path.Combine(_temp.FullName, "out", "Pakko.store.msixbundle");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "the old one");
        string sha = fault == "hash" ? new string('A', 64) : Convert.ToHexString(SHA256.HashData(served));
        int size = fault == "size" ? served.Length - 1 : served.Length;
        using HttpListener listener = Listen(out string address);
        Task serving = ServeOneAsync(listener, fault == "missing" ? null : served);

        string script = $"Save-StoreBundle ([pscustomobject]@{{ FullName = 'p'; Version = [version]'1.14.1.0'; Sha256 = '{sha}'; Size = {size} }}) @([uri]'{address}') '{target}'";
        await Task.Run(() => ShouldRefuse(script, reason));

        await serving;
        (await File.ReadAllTextAsync(target)).Should().Be("the old one");
        Directory.GetFiles(Path.GetDirectoryName(target)!).Should().ContainSingle();
    }

    // The service names more files than the bundle.
    [Fact]
    public async Task TheRightFile_AfterAWrongOne_TakesTheOldOnesPlace()
    {
        byte[] served = await File.ReadAllBytesAsync(Bundle());
        string target = Path.Combine(_temp.FullName, "Pakko.store.msixbundle");
        await File.WriteAllTextAsync(target, "the old one");
        using HttpListener listener = Listen(out string address);
        var serving = Task.Run(async () =>
        {
            await ServeOneAsync(listener, [1, 2, 3]);
            await ServeOneAsync(listener, served);
        });

        (int exitCode, string output) = await Task.Run(() => Run(Save(served, address, "1.14.1.0", target)));

        exitCode.Should().Be(0, output);
        await serving;
        (await File.ReadAllBytesAsync(target)).Should().Equal(served);
    }

    [Fact]
    public async Task ADownloadOfAnotherVersion_IsRefused()
    {
        byte[] served = await File.ReadAllBytesAsync(Bundle());
        string target = Path.Combine(_temp.FullName, "Pakko.store.msixbundle");
        using HttpListener listener = Listen(out string address);
        Task serving = ServeOneAsync(listener, served);

        await Task.Run(() => ShouldRefuse(Save(served, address, "1.15.0.0", target), "is version 1.14.1.0"));

        await serving;
        File.Exists(target).Should().BeFalse();
    }

    // No bundle of ours can carry the Store's signature, so here that one check is set aside.
    private static string Save(byte[] served, string address, string version, string target) =>
        "function Get-BundleCertificate { } function Assert-StoreSignature { } "
        + $"Save-StoreBundle ([pscustomobject]@{{ FullName = 'p'; Version = [version]'{version}'; Sha256 = '{Convert.ToHexString(SHA256.HashData(served))}'; Size = {served.Length} }}) @([uri]'{address}', [uri]'{address}') '{target}'";

    private static string StoreCertificates =>
        $"$certificates = [Security.Cryptography.X509Certificates.X509Certificate2Collection]::new(); $certificates.ImportFromPemFile('{Path.Combine(RepoRoot, "tests", "Archiver.Core.Tests", "Fixtures", "files", "store-1.14.1.0-signer.pem")}');";

    private static HttpListener Listen(out string address)
    {
        // A port in use throws; another is tried.
        for (int attempt = 0; ; attempt++)
        {
            address = $"http://localhost:{Random.Shared.Next(20000, 60000)}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(address);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                listener.Close();
            }
        }
    }

    private static async Task ServeOneAsync(HttpListener listener, byte[]? body)
    {
        HttpListenerContext context = await listener.GetContextAsync();
        try
        {
            context.Response.StatusCode = body is null ? 404 : 200;
            if (body is not null)
                await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
        catch (HttpListenerException)
        {
            // The script stopped reading a file larger than it expects.
        }
    }

    private string Bundle(string? name = "PavloRybchenko.Pakko", string? publisher = Publisher, string? version = "1.14.1.0")
    {
        string path = Path.Combine(_temp.FullName, "test.msixbundle");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        ZipArchiveEntry entry = zip.CreateEntry(name is null ? "other.xml" : "AppxMetadata/AppxBundleManifest.xml");
        using var writer = new StreamWriter(entry.Open());
        writer.Write($"<Bundle xmlns=\"http://schemas.microsoft.com/appx/2013/bundle\"><Identity Name=\"{name}\" Publisher=\"{publisher}\" Version=\"{version}\"/></Bundle>");
        return path;
    }

    private static string Catalogue(string algorithm = "SHA256", string name = "PavloRybchenko.Pakko")
    {
        string hash = Convert.ToBase64String(new byte[32]);
        string Package(string version) =>
            $"{{\"PackageFullName\":\"{name}_{version}_neutral_~_955q7mnhfhmp4\",\"Hash\":\"{hash}\",\"HashAlgorithm\":\"{algorithm}\",\"MaxDownloadSizeInBytes\":5}}";
        return "('{\"Product\":{\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"FulfillmentData\":{\"WuCategoryId\":\"c\"},\"Packages\":["
            + Package("1.14.1.0") + "," + Package("1.13.1.0") + "]}}}]}}' | ConvertFrom-Json)";
    }

    private static void ShouldRefuse(string script, string reason)
    {
        (int exitCode, string output) = Run(script);

        exitCode.Should().Be(3, output);
        output.Should().Contain(reason);
    }

    // Exit code 3 is the script's own refusal, apart from pwsh failing to run it.
    private static (int ExitCode, string Output) Run(string script)
    {
        string library = Path.Combine(RepoRoot, "scripts", "StoreBundle.ps1");
        string command = $"$ErrorActionPreference = 'Stop'; Set-StrictMode -Version Latest; . '{library}'; try {{ {script} }} catch {{ [Console]::Out.WriteLine($_.Exception.Message); exit 3 }}";
        string pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "pwsh.exe"))
            .First(File.Exists);
        var start = new ProcessStartInfo(pwsh)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in (string[])["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command))])
            start.ArgumentList.Add(argument);

        using Process process = Process.Start(start)!;
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderr.GetAwaiter().GetResult());
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
