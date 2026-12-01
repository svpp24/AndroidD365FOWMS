// Storage for the item sync cache: the container hsmo-sku in the Function App's own storage
// account (AzureWebJobsStorage). Handhelds read the snapshot parts through short-lived read-only
// links: signed with the account key when the setting is a connection string, otherwise with a
// user delegation key (the identity needs Storage Blob Data Contributor, as for hsmo-hub).
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;

namespace HsMobileOps.TokenFunction.Sku;

public sealed class AzureSkuFiles : ISkuFiles
{
    public const string ContainerName = "hsmo-sku";
    private readonly BlobServiceClient _service;
    private readonly BlobContainerClient _container;
    private bool _created;
    private (UserDelegationKey Key, DateTimeOffset Until)? _delegation;

    public AzureSkuFiles(BlobServiceClient service)
    {
        _service = service;
        _container = service.GetBlobContainerClient(ContainerName);
    }

    public static AzureSkuFiles FromSettings(Func<string, string?> setting)
    {
        var connection = setting("AzureWebJobsStorage");
        if (!string.IsNullOrWhiteSpace(connection)) return new AzureSkuFiles(new BlobServiceClient(connection));
        var endpoint = setting("AzureWebJobsStorage__blobServiceUri");
        var account = setting("AzureWebJobsStorage__accountName");
        if (string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(account)) endpoint = $"https://{account}.blob.core.windows.net";
        if (string.IsNullOrWhiteSpace(endpoint)) throw new InvalidOperationException("No AzureWebJobsStorage setting - the item sync cache needs the Function App's storage.");
        var clientId = setting("AzureWebJobsStorage__clientId");
        Azure.Core.TokenCredential credential = string.IsNullOrWhiteSpace(clientId)
            ? new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.SystemAssigned)
            : new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.FromUserAssignedClientId(clientId));
        return new AzureSkuFiles(new BlobServiceClient(new Uri(endpoint), credential));
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_created) return;
        await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        _created = true;
    }

    public async Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await _container.GetBlobClient(path).UploadAsync(new BinaryData(data),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }

    public async Task<byte[]?> GetAsync(string path, CancellationToken ct)
    {
        await EnsureAsync(ct);
        try { return (await _container.GetBlobClient(path).DownloadContentAsync(ct)).Value.Content.ToArray(); }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return (await _container.GetBlobClient(path).ExistsAsync(ct)).Value;
    }

    public async Task<string> ReadLinkAsync(string path, TimeSpan valid, CancellationToken ct)
    {
        var blob = _container.GetBlobClient(path);
        var sas = new BlobSasBuilder(BlobSasPermissions.Read, DateTimeOffset.UtcNow.Add(valid))
        {
            BlobContainerName = ContainerName, BlobName = path, Resource = "b", StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        if (blob.CanGenerateSasUri) return blob.GenerateSasUri(sas).ToString();
        if (_delegation is not { } d || d.Until < DateTimeOffset.UtcNow.Add(valid).AddMinutes(10))
        {
            var key = await _service.GetUserDelegationKeyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(6), ct);
            _delegation = d = (key.Value, DateTimeOffset.UtcNow.AddHours(6));
        }
        return new BlobUriBuilder(blob.Uri) { Sas = sas.ToSasQueryParameters(d.Key, _service.AccountName) }.ToUri().ToString();
    }

    public async Task<IReadOnlyList<(string Path, DateTimeOffset Written, long Bytes)>> ListAsync(string prefix, CancellationToken ct)
    {
        await EnsureAsync(ct);
        var list = new List<(string, DateTimeOffset, long)>();
        await foreach (var b in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
            list.Add((b.Name, b.Properties.LastModified ?? DateTimeOffset.MinValue, b.Properties.ContentLength ?? 0));
        return list;
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await _container.GetBlobClient(path).DeleteIfExistsAsync(cancellationToken: ct);
    }
}

/// <summary>For tests: the same behaviour in memory; links are memory://path.</summary>
public sealed class MemorySkuFiles(Func<DateTimeOffset>? clock = null) : ISkuFiles
{
    private readonly Dictionary<string, (byte[] Data, DateTimeOffset Written)> _files = [];
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();
    public IReadOnlyCollection<string> Paths { get { lock (_files) return _files.Keys.ToList(); } }

    public Task PutAsync(string path, byte[] data, string contentType, CancellationToken ct)
    {
        lock (_files) _files[path] = (data.ToArray(), Now);
        return Task.CompletedTask;
    }

    public Task<byte[]?> GetAsync(string path, CancellationToken ct)
    {
        lock (_files) return Task.FromResult(_files.TryGetValue(path, out var f) ? f.Data.ToArray() : null);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        lock (_files) return Task.FromResult(_files.ContainsKey(path));
    }

    public Task<string> ReadLinkAsync(string path, TimeSpan valid, CancellationToken ct) => Task.FromResult("memory://" + path);

    public Task<IReadOnlyList<(string Path, DateTimeOffset Written, long Bytes)>> ListAsync(string prefix, CancellationToken ct)
    {
        lock (_files)
            return Task.FromResult<IReadOnlyList<(string, DateTimeOffset, long)>>(
                _files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(f => (f.Key, f.Value.Written, (long)f.Value.Data.Length)).ToList());
    }

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        lock (_files) _files.Remove(path);
        return Task.CompletedTask;
    }
}
