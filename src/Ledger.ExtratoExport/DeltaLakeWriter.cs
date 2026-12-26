using System.Globalization;
using System.Text;
using System.Text.Json;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Ledger.ExtratoExport;

public interface IDeltaTarget
{
    Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken);
}

public sealed class LocalDeltaTarget : IDeltaTarget
{
    private readonly string _root;

    public LocalDeltaTarget(string root)
    {
        _root = root;
        Directory.CreateDirectory(_root);
    }

    public async Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken)
    {
        var fullPath = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        await using var file = File.Create(fullPath);
        await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
    }
}

public static class DeltaLakeWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static async Task WriteAsync(
        IDeltaTarget target,
        IReadOnlyList<ExtratoExportDocument> documents,
        string mesReferencia,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(mesReferencia);

        var schema = CreateSchema();
        var parquetFileName = $"part-00000-{mesReferencia}.parquet";
        await using var parquetStream = new MemoryStream();
        await WriteParquetAsync(parquetStream, schema, documents, cancellationToken).ConfigureAwait(false);
        parquetStream.Position = 0;
        await target.WriteAsync(parquetFileName, parquetStream, cancellationToken).ConfigureAwait(false);

        var commit = BuildCommitLog(parquetFileName, parquetStream.Length, documents.Count, mesReferencia);
        await using var commitStream = new MemoryStream(Encoding.UTF8.GetBytes(commit));
        await target.WriteAsync("_delta_log/00000000000000000000.json", commitStream, cancellationToken).ConfigureAwait(false);
    }

    private static ParquetSchema CreateSchema()
    {
        return new ParquetSchema(
            new DataField<string>("contaId"),
            new DataField<string>("operationId"),
            new DataField<string>("correlationId"),
            new DataField<string>("tipo"),
            new DataField<long>("valorCentavos"),
            new DataField<long>("saldoAposCentavos"),
            new DataField<string>("parceiroContaId"),
            new DataField<string>("dataHoraUtc"),
            new DataField<string>("mesReferencia"));
    }

    private static async Task WriteParquetAsync(
        Stream stream,
        ParquetSchema schema,
        IReadOnlyList<ExtratoExportDocument> documents,
        CancellationToken cancellationToken)
    {
        using var writer = await ParquetWriter.CreateAsync(schema, stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        using var rowGroup = writer.CreateRowGroup();
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[0], documents.Select(static d => d.ContaId).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[1], documents.Select(static d => d.OperationId).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[2], documents.Select(static d => d.CorrelationId).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[3], documents.Select(static d => d.Tipo).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[4], documents.Select(static d => d.ValorCentavos).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[5], documents.Select(static d => d.SaldoAposCentavos).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[6], documents.Select(static d => d.ParceiroContaId).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[7], documents.Select(static d => d.DataHoraUtc.ToString("O", CultureInfo.InvariantCulture)).ToArray()), cancellationToken).ConfigureAwait(false);
        await rowGroup.WriteColumnAsync(new DataColumn(schema.DataFields[8], documents.Select(static d => d.MesReferencia).ToArray()), cancellationToken).ConfigureAwait(false);
    }

    private static string BuildCommitLog(string parquetFileName, long size, int numRecords, string mesReferencia)
    {
        var schemaString = JsonSerializer.Serialize(new
        {
            type = "struct",
            fields = new object[]
            {
                Field("contaId", "string"),
                Field("operationId", "string"),
                Field("correlationId", "string"),
                Field("tipo", "string"),
                Field("valorCentavos", "long"),
                Field("saldoAposCentavos", "long"),
                Field("parceiroContaId", "string"),
                Field("dataHoraUtc", "string"),
                Field("mesReferencia", "string"),
            },
        }, JsonOptions);

        var protocol = JsonSerializer.Serialize(new
        {
            protocol = new { minReaderVersion = 1, minWriterVersion = 2 },
        }, JsonOptions);

        var metadata = JsonSerializer.Serialize(new
        {
            metaData = new
            {
                id = DeterministicGuid($"ledger-extrato-{mesReferencia}").ToString(),
                format = new { provider = "parquet", options = new Dictionary<string, string>() },
                schemaString,
                partitionColumns = Array.Empty<string>(),
                configuration = new Dictionary<string, string>(),
                createdTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        }, JsonOptions);

        var add = JsonSerializer.Serialize(new
        {
            add = new
            {
                path = parquetFileName,
                partitionValues = new Dictionary<string, string>(),
                size,
                modificationTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                dataChange = true,
                stats = JsonSerializer.Serialize(new { numRecords }, JsonOptions),
            },
        }, JsonOptions);

        return string.Join('\n', protocol, metadata, add) + "\n";
    }

    private static object Field(string name, string type) => new
    {
        name,
        type,
        nullable = true,
        metadata = new Dictionary<string, object>(),
    };

    private static Guid DeterministicGuid(string input)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
