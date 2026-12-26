using System.Globalization;
using Amazon.Runtime;
using Amazon.S3;
using Ledger.ExtratoExport;
using MongoDB.Driver;

const string usage = "Uso: Ledger.ExtratoExport [--mes yyyy-MM] [--local-output <diretorio>]";

string? mes = null;
string? localOutput = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--mes" when i + 1 < args.Length:
            mes = args[++i];
            break;
        case "--local-output" when i + 1 < args.Length:
            localOutput = args[++i];
            break;
        default:
            Console.Error.WriteLine($"Argumento invalido: {args[i]}");
            Console.Error.WriteLine(usage);
            return 2;
    }
}

mes ??= Environment.GetEnvironmentVariable("EXTRATO_MES_REFERENCIA");
mes ??= DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
if (!DateTime.TryParseExact(mes, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var mesDate))
{
    Console.Error.WriteLine("--mes deve estar no formato yyyy-MM.");
    return 2;
}

var referencedMonth = mesDate.ToString("yyyy-MM", CultureInfo.InvariantCulture);
var mongoConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Mongo")
    ?? throw new InvalidOperationException("ConnectionStrings__Mongo nao configurada.");
var databaseName = Environment.GetEnvironmentVariable("Mongo__ExtratoDatabase") ?? "ledger_extrato";
var collectionName = Environment.GetEnvironmentVariable("Mongo__ExtratoCollection") ?? "movimentacoes";

var client = new MongoClient(mongoConnection);
var collection = client.GetDatabase(databaseName).GetCollection<ExtratoExportDocument>(collectionName);
var filter = Builders<ExtratoExportDocument>.Filter.Eq(static x => x.MesReferencia, referencedMonth);
var documents = await collection.Find(filter)
    .Sort(Builders<ExtratoExportDocument>.Sort.Ascending(static x => x.DataHoraUtc))
    .ToListAsync()
    .ConfigureAwait(false);

localOutput ??= Environment.GetEnvironmentVariable("EXTRATO_LOCAL_OUTPUT");
IDeltaTarget target;
AmazonS3Client? s3Client = null;
if (!string.IsNullOrWhiteSpace(localOutput))
{
    target = new LocalDeltaTarget(localOutput);
}
else
{
    var uri = new Uri(Environment.GetEnvironmentVariable("DELTA_EXTRATO_URI") ?? "s3://ledger-delta/extrato/mes_anterior");
    if (!string.Equals(uri.Scheme, "s3", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException("DELTA_EXTRATO_URI deve usar o esquema s3://.");
    }

    var endpoint = Environment.GetEnvironmentVariable("MINIO_ENDPOINT") ?? "minio:9000";
    if (!endpoint.Contains("://", StringComparison.Ordinal))
    {
        endpoint = $"http://{endpoint}";
    }

    var config = new AmazonS3Config
    {
        ServiceURL = endpoint,
        ForcePathStyle = true,
        UseHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
        AuthenticationRegion = "us-east-1",
    };
    var credentials = new BasicAWSCredentials(
        Environment.GetEnvironmentVariable("MINIO_ROOT_USER") ?? "ledger",
        Environment.GetEnvironmentVariable("MINIO_ROOT_PASSWORD") ?? throw new InvalidOperationException("MINIO_ROOT_PASSWORD nao configurado."));
    s3Client = new AmazonS3Client(credentials, config);
    target = new S3DeltaTarget(s3Client, uri.Host, uri.AbsolutePath);
}

await DeltaLakeWriter.WriteAsync(target, documents, referencedMonth, CancellationToken.None).ConfigureAwait(false);
s3Client?.Dispose();
Console.WriteLine($"Extrato {referencedMonth}: {documents.Count} documento(s) exportado(s) para Delta.");
return 0;
