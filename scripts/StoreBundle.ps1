#Requires -Version 7.0
# T-F646: Pakko's bundle as the Microsoft Store delivers it. Dot-sourced by Get-StoreBundle.ps1.
# Microsoft's catalogue names the published versions and their SHA-256, its delivery service names the address of the file.
# The service is not documented for this use and serves the file over plain http: nothing it says is trusted, the file is
# kept only once the three Assert functions below pass. The request shapes: docs/DECISIONS.md, T-F646.

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:StoreProductId = '9P5MW010D8PR'
$script:StorePackageName = 'PavloRybchenko.Pakko'
$script:StorePublisher = 'CN=EF3EC84C-8287-4FC3-BB4F-FCCEBA116BCE'
$script:StoreSigningUsage = '1.3.6.1.4.1.311.76.3.1'
# Microsoft Root Certificate Authority 2011, the root of Microsoft Marketplace's certificates.
$script:MicrosoftRootThumbprint = '8F43288AD272F3103B6FB1428485EA3014C0BCFE'
$script:DeliveryNamespace = 'http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService'
$script:DeliveryAddress = 'https://fe3.delivery.mp.microsoft.com/ClientWebService/client.asmx'
$script:DeviceAttributes = 'InstallLanguage=en-US;OSUILocale=en-US;InstallationType=Client;OSSkuId=48;App=WU;AttrDataVer=21;' +
    'AppVer=10.0.26100.1;OSVersion=10.0.26100.1;OSArchitecture=AMD64;FlightRing=Retail;CurrentBranch=ge_release;' +
    'BranchReadinessLevel=CB;IsFlightingEnabled=0;IsDeviceRetailDemo=0;UpdateManagementGroup=2;DeviceFamily=Windows.Desktop;'

# --- What the Store publishes ---

function Get-StoreCatalogue {
    $address = "https://displaycatalog.mp.microsoft.com/v7.0/products/$script:StoreProductId`?market=US&languages=en-US&fieldsTemplate=Details"
    return Invoke-RestMethod -Uri $address -TimeoutSec 60 -MaximumRetryCount 3 -RetryIntervalSec 10
}

# The newest version of Pakko the catalogue lists, or the one asked for: its full name, version, SHA-256 and size.
function Select-StorePackage($Catalogue, [string] $Version) {
    $properties = @($Catalogue.Product.DisplaySkuAvailabilities)[0].Sku.Properties
    $found = @(foreach ($package in $properties.Packages) {
        if ($package.PackageFullName -notmatch "^$([regex]::Escape($script:StorePackageName))_(\d+\.\d+\.\d+\.\d+)_neutral_~_") { continue }
        if ($package.HashAlgorithm -ne 'SHA256') { throw "The Store lists $($package.PackageFullName) with a $($package.HashAlgorithm) hash, not SHA256." }
        [pscustomobject]@{
            FullName = $package.PackageFullName
            Version  = [version]$Matches[1]
            Sha256   = [Convert]::ToHexString([Convert]::FromBase64String($package.Hash))
            Size     = [long]$package.MaxDownloadSizeInBytes
            Category = $properties.FulfillmentData.WuCategoryId
        }
    })
    if ($Version) { $found = @($found | Where-Object Version -eq ([version]$Version)) }
    if ($found.Count -eq 0) { throw "The Store lists no bundle of $script:StorePackageName $Version".TrimEnd() + '.' }
    return $found | Sort-Object Version | Select-Object -Last 1
}

# --- Where its file is ---

function Invoke-DeliveryService([string] $Address, [string] $Action, [string] $Body) {
    $now = [DateTime]::UtcNow
    $created = $now.ToString('yyyy-MM-ddTHH:mm:ss.000Z', [cultureinfo]::InvariantCulture)
    $expires = $now.AddMinutes(5).ToString('yyyy-MM-ddTHH:mm:ss.000Z', [cultureinfo]::InvariantCulture)
    $utility = 'http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd'
    $envelope = @"
<s:Envelope xmlns:a="http://www.w3.org/2005/08/addressing" xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Header>
<a:Action s:mustUnderstand="1">$script:DeliveryNamespace/$Action</a:Action><a:MessageID>urn:uuid:$([guid]::NewGuid())</a:MessageID><a:To s:mustUnderstand="1">$Address</a:To>
<o:Security s:mustUnderstand="1" xmlns:o="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd">
<Timestamp xmlns="$utility"><Created>$created</Created><Expires>$expires</Expires></Timestamp>
<wuws:WindowsUpdateTicketsToken wsu:id="ClientMSA" xmlns:wsu="$utility" xmlns:wuws="http://schemas.microsoft.com/msus/2014/10/WindowsUpdateAuthorization"><TicketType Name="MSA" Version="1.0" Policy="MBI_SSL"><User/></TicketType></wuws:WindowsUpdateTicketsToken>
</o:Security></s:Header><s:Body>$Body</s:Body></s:Envelope>
"@
    $answer = Invoke-WebRequest -Uri $Address -Method Post -ContentType 'application/soap+xml; charset=utf-8' -Body $envelope -TimeoutSec 60 -MaximumRetryCount 3 -RetryIntervalSec 10
    return [xml]$answer.Content
}

function Get-XmlText([xml] $Answer, [string] $Name) {
    $node = $Answer.SelectSingleNode("//*[local-name()='$Name']")
    if (-not $node) { throw "The delivery service's answer has no $Name." }
    return $node.InnerText
}

# The update of that package in a SyncUpdates answer, or nothing.
function Find-DeliveryUpdate([xml] $Answer, [string] $FullName) {
    foreach ($update in $Answer.SelectNodes("//*[local-name()='NewUpdates']/*[local-name()='UpdateInfo']")) {
        $fragment = $update.SelectSingleNode("*[local-name()='Xml']")
        if (-not $fragment) { continue }
        # The fragment has several roots.
        $described = [xml]"<update>$($fragment.InnerText)</update>"
        if (-not $described.SelectSingleNode("//*[local-name()='AppxMetadata'][@PackageMoniker='$FullName']")) { continue }
        $identity = $described.SelectSingleNode("/update/*[local-name()='UpdateIdentity']")
        return [pscustomobject]@{ Id = [guid]$identity.UpdateID; Revision = [int]$identity.RevisionNumber }
    }
}

function Get-StoreFileAddress($Package) {
    $namespace = $script:DeliveryNamespace
    $now = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [cultureinfo]::InvariantCulture)
    $cookie = Invoke-DeliveryService -Address $script:DeliveryAddress -Action GetCookie -Body "<GetCookie xmlns=`"$namespace`"><oldCookie/><lastChange>2015-10-21T17:01:07Z</lastChange><currentTime>$now</currentTime><protocolVersion>1.40</protocolVersion></GetCookie>"
    $expiration = Get-XmlText $cookie 'Expiration'
    $data = Get-XmlText $cookie 'EncryptedData'

    # Each answer offers what depends on the updates named so far; the app comes in the third round.
    $known = [System.Collections.Generic.HashSet[int]]::new()
    $update = $null
    for ($round = 0; $round -lt 10 -and -not $update; $round++) {
        $ids = -join ($known | ForEach-Object { "<int>$_</int>" })
        $answer = Invoke-DeliveryService -Address $script:DeliveryAddress -Action SyncUpdates -Body @"
<SyncUpdates xmlns="$namespace"><cookie><Expiration>$expiration</Expiration><EncryptedData>$data</EncryptedData></cookie><parameters><ExpressQuery>false</ExpressQuery>
<InstalledNonLeafUpdateIDs>$ids</InstalledNonLeafUpdateIDs><OtherCachedUpdateIDs/><SkipSoftwareSync>false</SkipSoftwareSync><NeedTwoGroupOutOfScopeUpdates>true</NeedTwoGroupOutOfScopeUpdates>
<FilterAppCategoryIds><CategoryIdentifier><Id>$([guid]$Package.Category)</Id></CategoryIdentifier></FilterAppCategoryIds><TreatAppCategoryIdsAsInstalled>true</TreatAppCategoryIdsAsInstalled><AlsoPerformRegularSync>false</AlsoPerformRegularSync><ComputerSpec/>
<ExtendedUpdateInfoParameters><XmlUpdateFragmentTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType></XmlUpdateFragmentTypes><Locales><string>en-US</string><string>en</string></Locales></ExtendedUpdateInfoParameters>
<ClientPreferredLanguages><string>en-US</string></ClientPreferredLanguages><ProductsParameters><SyncCurrentVersionOnly>false</SyncCurrentVersionOnly><DeviceAttributes>$script:DeviceAttributes</DeviceAttributes><CallerAttributes>Interactive=1;IsSeeker=0;</CallerAttributes><Products/></ProductsParameters></parameters></SyncUpdates>
"@
        $update = Find-DeliveryUpdate $answer $Package.FullName
        $before = $known.Count
        foreach ($id in $answer.SelectNodes("//*[local-name()='NewUpdates']/*[local-name()='UpdateInfo']/*[local-name()='ID']")) { [void]$known.Add([int]$id.InnerText) }
        if ($known.Count -eq $before) { break }
    }
    if (-not $update) { throw "The delivery service does not offer $($Package.FullName)." }

    $files = Invoke-DeliveryService -Address "$script:DeliveryAddress/secured" -Action GetExtendedUpdateInfo2 -Body @"
<GetExtendedUpdateInfo2 xmlns="$namespace"><updateIDs><UpdateIdentity><UpdateID>$($update.Id)</UpdateID><RevisionNumber>$($update.Revision)</RevisionNumber></UpdateIdentity></updateIDs>
<infoTypes><XmlUpdateFragmentType>FileUrl</XmlUpdateFragmentType></infoTypes><deviceAttributes>$script:DeviceAttributes</deviceAttributes></GetExtendedUpdateInfo2>
"@
    $addresses = @($files.SelectNodes("//*[local-name()='FileLocation']/*[local-name()='Url']") | ForEach-Object { [uri]$_.InnerText })
    if ($addresses.Count -eq 0) { throw "The delivery service names no file for $($Package.FullName)." }
    return $addresses
}

# --- Whether the file is the one ---

function Assert-StoreFileHash([string] $Path, [string] $Sha256) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) { throw "The file's SHA-256 is $actual, the Store's catalogue has $Sha256." }
}

# The certificates a bundle's signature carries: with them the chain is built without asking the network for one.
function Get-BundleCertificate([string] $Path) {
    $bundle = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $bundle.GetEntry('AppxSignature.p7x')
        if (-not $entry) { throw 'The bundle has no AppxSignature.p7x.' }
        $bytes = [System.IO.MemoryStream]::new()
        $stream = $entry.Open()
        try { $stream.CopyTo($bytes) } finally { $stream.Dispose() }
    } finally { $bundle.Dispose() }
    $signature = [System.Security.Cryptography.Pkcs.SignedCms]::new()
    # The four bytes before the signature are the format's own mark, "PKCX".
    $signature.Decode([byte[]]($bytes.ToArray() | Select-Object -Skip 4))
    return $signature.Certificates
}

# The Store signs with a certificate valid for days, so its chain is built for the time it was issued; whether the
# signature held when it was made is Windows' own verdict, the status.
function Assert-StoreSignature([string] $Status, [System.Security.Cryptography.X509Certificates.X509Certificate2] $Signer, $Others = @()) {
    if ($Status -ne 'Valid' -or -not $Signer) { throw "The file's signature is not valid: $Status." }
    if ($Signer.Subject -ne $script:StorePublisher) { throw "The file is signed for $($Signer.Subject), not $script:StorePublisher." }
    $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
    try {
        $chain.ChainPolicy.RevocationMode = 'NoCheck'
        $chain.ChainPolicy.VerificationTime = $Signer.NotBefore.AddMinutes(1)
        [void]$chain.ChainPolicy.ApplicationPolicy.Add([System.Security.Cryptography.Oid]::new($script:StoreSigningUsage))
        foreach ($other in $Others) { [void]$chain.ChainPolicy.ExtraStore.Add($other) }
        $built = $chain.Build($Signer)
        $root = $chain.ChainElements[$chain.ChainElements.Count - 1].Certificate.Thumbprint
        if (-not $built -or $root -ne $script:MicrosoftRootThumbprint) {
            throw "The file is not signed by the Microsoft Store: $($Signer.Issuer) $(-join ($chain.ChainStatus | ForEach-Object StatusInformation))".TrimEnd() + '.'
        }
    } finally { $chain.Dispose() }
}

function Assert-StoreBundleIdentity([string] $Path, [version] $Version) {
    $bundle = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $bundle.GetEntry('AppxMetadata/AppxBundleManifest.xml')
        if (-not $entry) { throw 'The file is not an app bundle: it has no AppxBundleManifest.xml.' }
        $reader = [System.IO.StreamReader]::new($entry.Open())
        try { $identity = ([xml]$reader.ReadToEnd()).Bundle.Identity } finally { $reader.Dispose() }
    } finally { $bundle.Dispose() }
    if ($identity.Name -ne $script:StorePackageName -or $identity.Publisher -ne $script:StorePublisher) {
        throw "The bundle is $($identity.Name) of $($identity.Publisher), not $script:StorePackageName of $script:StorePublisher."
    }
    if ([version]$identity.Version -ne $Version) { throw "The bundle is version $($identity.Version), not $Version." }
}

function Assert-StoreBundle([string] $Path, $Package) {
    Assert-StoreFileHash $Path $Package.Sha256
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    $others = $signature.Status -eq 'Valid' ? (Get-BundleCertificate $Path) : @()
    Assert-StoreSignature -Status $signature.Status -Signer $signature.SignerCertificate -Others $others
    Assert-StoreBundleIdentity $Path $Package.Version
}

# Downloads what the catalogue describes to a file beside the target and moves it there once it has passed.
function Save-StoreBundle($Package, [uri[]] $Addresses, [string] $OutputPath) {
    # Windows reads a bundle's signature only from a file with the bundle's own extension.
    $partial = "$OutputPath.partial.msixbundle"
    $client = [System.Net.Http.HttpClient]::new()
    try {
        $client.Timeout = [TimeSpan]::FromMinutes(10)
        # No more than the catalogue's size is ever taken in.
        $client.MaxResponseContentBufferSize = $Package.Size
        $refused = @()
        foreach ($address in $Addresses) {
            try {
                [System.IO.File]::WriteAllBytes($partial, $client.GetByteArrayAsync($address).GetAwaiter().GetResult())
                # The service names more files than the bundle; the hash tells which one it is.
                Assert-StoreFileHash $partial $Package.Sha256
            } catch {
                $refused += "$($address.Host): $($_.Exception.Message)"
                continue
            }
            Assert-StoreBundle $partial $Package
            [System.IO.File]::Move($partial, $OutputPath, $true)
            return
        }
        throw "No file of $($Package.FullName) passed. $($refused -join ' ')"
    } finally {
        $client.Dispose()
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
    }
}
