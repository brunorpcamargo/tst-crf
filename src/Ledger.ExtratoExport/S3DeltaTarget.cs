using Amazon.S3;
using Amazon.S3.Model;

namespace Ledger.ExtratoExport;

public sealed class S3DeltaTarget : IDeltaTarget
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly string _prefix;

    public S3DeltaTarget(AmazonS3Client client, string bucket, string prefix)
    {
        _client = client;
        _bucket = bucket;
        _prefix = prefix.Trim('/');
    }

    public async Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken)
    {
        var key = string.IsNullOrEmpty(_prefix) ? relativePath : $"{_prefix}/{relativePath}";
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = relativePath.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "application/octet-stream",
        };
        await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
