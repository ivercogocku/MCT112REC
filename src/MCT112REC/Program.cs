using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MCT112REC;

internal static class Program
{
    private const int PhysicalBlockLength = 1014;
    private const int UsefulBlockLength = 1012;
    private const int HeaderLength = 128;

    private static int Main(string[] args)
    {
        try
        {
            var root = AppContext.BaseDirectory;
            var configPath = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(root, "CONFIG", "MCT112REC.CFG");
            if (!File.Exists(configPath))
            {
                Console.Error.WriteLine($"No existe la configuración: {configPath}");
                return 2;
            }

            var cfg = Config.Load(configPath);
            cfg.EnsureDirectories();
            var runId = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8];
            var started = DateTime.Now;
            var logger = new BatchLogger(cfg.LogDirectory, runId);
            logger.Info($"MCT112REC v1.0.0 | RUN_ID={runId}");
            logger.Info($"CFG={configPath}");
            logger.Info($"Inicio={started:O}");

            var files = Directory.GetFiles(cfg.InputDirectory, cfg.Mask, SearchOption.TopDirectoryOnly)
                .Where(f => string.Equals(Path.GetExtension(f), ".blk", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();

            if (files.Length == 0)
            {
                logger.Info("No hay archivos BLK para procesar.");
                logger.Close();
                ReportWriter.Write(cfg.ReportDirectory, runId, started, DateTime.Now, Array.Empty<FileResult>(), "VALIDADO");
                return 0;
            }

            var results = new List<FileResult>();
            foreach (var file in files)
            {
                var result = ProcessFile(file, cfg, runId, logger);
                results.Add(result);
            }

            var batchStatus = results.Any(r => r.Status == "RECHAZADO") || results.Any(r => r.Status == "OBSERVADO")
                ? "OBSERVADO" : "VALIDADO";
            logger.Info($"Estado lote={batchStatus}");
            logger.Info($"Fin={DateTime.Now:O}");
            logger.Close();
            ReportWriter.Write(cfg.ReportDirectory, runId, started, DateTime.Now, results, batchStatus);
            return batchStatus == "VALIDADO" ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 3;
        }
    }

    private static FileResult ProcessFile(string inputPath, Config cfg, string runId, BatchLogger logger)
    {
        var started = DateTime.Now;
        var name = Path.GetFileName(inputPath);
        var result = new FileResult { InputFile = name, Status = "RECHAZADO", Started = started };
        string? tempPath = null;
        string? publishedPath = null;

        try
        {
            var inputBytes = File.ReadAllBytes(inputPath);
            result.InputBytes = inputBytes.Length;
            result.Sha256 = Convert.ToHexString(SHA256.HashData(inputBytes));
            logger.Info($"--- Archivo {name} | inicio={started:O} | bytes={inputBytes.Length} | SHA256={result.Sha256}");

            var parsed = BlkParser.Parse(inputBytes, cfg, logger);
            result.PhysicalBlocks = parsed.PhysicalBlocks;
            result.LogicalRecords = parsed.Records.Count;
            result.Mti1240 = parsed.Records.Count(r => r.Mti == "1240");
            result.Mti1644 = parsed.Records.Count(r => r.Mti == "1644");
            result.MtiOther = parsed.Records.Count - result.Mti1240 - result.Mti1644;

            if (parsed.Records.Count == 0)
                throw new InvalidDataException("No se encontraron registros lógicos.");

            var header = EbcHeader.Build(cfg.HeaderTemplatePath, DateTime.Now, logger);
            var ebc = EbcWriter.Build(header, parsed.Records);
            result.OutputBytes = ebc.Length;
            result.OutputRecords = parsed.Records.Count;
            result.OutputSha256 = Convert.ToHexString(SHA256.HashData(ebc));

            var baseName = Path.GetFileNameWithoutExtension(name);
            var outputName = $"{baseName}_{runId}.EBC";
            tempPath = Path.Combine(cfg.TempDirectory, outputName + ".tmp");
            publishedPath = Path.Combine(cfg.OutputDirectory, outputName);
            if (File.Exists(publishedPath))
                throw new IOException($"El archivo de salida ya existe: {publishedPath}");

            File.WriteAllBytes(tempPath, ebc);
            var check = File.ReadAllBytes(tempPath);
            if (!check.AsSpan().SequenceEqual(ebc))
                throw new InvalidDataException("La validación binaria del temporal falló.");

            ValidateEbc(check, parsed.Records, cfg, result, logger);
            File.Move(tempPath, publishedPath, false);
            result.OutputFile = outputName;

            try
            {
                var processedName = $"{baseName}_{runId}.BLK";
                var processedPath = Path.Combine(cfg.ProcessedDirectory, processedName);
                if (File.Exists(processedPath))
                    throw new IOException($"El BLK procesado ya existe: {processedPath}");
                File.Move(inputPath, processedPath, false);
                result.ProcessedFile = processedName;
                result.Status = "VALIDADO";
            }
            catch (Exception moveEx)
            {
                result.Status = "OBSERVADO";
                result.Warnings.Add("EBC publicado, pero no se pudo mover el BLK a PROCESADOS: " + moveEx.Message);
                logger.Error(result.Warnings[^1]);
            }
        }
        catch (Exception ex)
        {
            result.Status = "RECHAZADO";
            result.Errors.Add(ex.Message);
            logger.Error($"Archivo {name}: {ex}");
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* preserve original error */ }
            }
        }
        finally
        {
            result.Ended = DateTime.Now;
            logger.Info($"Archivo {name} | estado={result.Status} | fin={result.Ended:O}");
        }
        return result;
    }

    private static void ValidateEbc(byte[] ebc, IReadOnlyList<LogicalRecord> expected, Config cfg, FileResult result, BatchLogger logger)
    {
        if (ebc.Length < HeaderLength)
            throw new InvalidDataException("EBC menor a la cabecera de 128 bytes.");
        var offset = HeaderLength;
        var count = 0;
        while (offset < ebc.Length)
        {
            if (offset + 4 > ebc.Length)
                throw new InvalidDataException($"Descriptor truncado en offset {offset}.");
            var len = ReadBigEndian24(ebc, offset + 1);
            var bodyStart = offset + 4;
            if (len <= 0 || bodyStart + len > ebc.Length)
                throw new InvalidDataException($"Longitud EBC inválida en offset {offset}: {len}.");
            var body = ebc.AsSpan(bodyStart, len);
            if (body.Length < 4)
                throw new InvalidDataException($"Registro EBC demasiado corto en offset {offset}.");
            count++;
            var alignedEnd = Align4(bodyStart + len);
            if (alignedEnd > ebc.Length)
                throw new InvalidDataException($"Alineamiento fuera de archivo en offset {offset}.");
            for (var p = bodyStart + len; p < alignedEnd; p++)
            {
                if (ebc[p] != 0x40)
                    throw new InvalidDataException($"Byte de relleno distinto de 0x40 en offset {p}.");
            }
            offset = alignedEnd;
        }
        if (offset != ebc.Length)
            throw new InvalidDataException("El archivo EBC no termina en un límite de registro.");
        if (count != expected.Count)
            throw new InvalidDataException($"Cantidad de registros EBC ({count}) distinta de BLK ({expected.Count}).");

        result.Validations.Add(new ValidationResult("EBC header 128 bytes", "OK", "Cabecera presente."));
        result.Validations.Add(new ValidationResult("Descriptores y longitudes", "OK", $"{count} registros dentro del límite."));
        result.Validations.Add(new ValidationResult("Alineamiento", "OK", "Relleno 0x40 verificado."));
        logger.Info($"Validación EBC OK: registros={count}, bytes={ebc.Length}");
    }

    private static int ReadBigEndian24(byte[] data, int offset) => (data[offset] << 16) | (data[offset + 1] << 8) | data[offset + 2];
    private static int Align4(int value) => (value + 3) & ~3;
}

internal sealed class Config
{
    public string InputDirectory { get; private init; } = "";
    public string OutputDirectory { get; private init; } = "";
    public string ProcessedDirectory { get; private init; } = "";
    public string ReportDirectory { get; private init; } = "";
    public string LogDirectory { get; private init; } = "";
    public string TempDirectory { get; private init; } = "";
    public string Mask { get; private init; } = "*.BLK";
    public string? HeaderTemplatePath { get; private init; }

    public static Config Load(string path)
    {
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('[')) continue;
            var idx = line.IndexOf('=');
            if (idx > 0) data[line[..idx].Trim()] = line[(idx + 1)..].Trim().Trim('"');
        }
        string Get(string key, string? fallback = null)
            => data.TryGetValue(key, out var v) ? v : fallback ?? throw new InvalidDataException($"Falta parámetro CFG: {key}");
        return new Config
        {
            InputDirectory = Path.GetFullPath(Get("RUTA_BLK")),
            OutputDirectory = Path.GetFullPath(Get("RUTA_EBC")),
            ProcessedDirectory = Path.GetFullPath(Get("RUTA_BLK_PROCESADOS")),
            ReportDirectory = Path.GetFullPath(Get("RUTA_EXCEL")),
            LogDirectory = Path.GetFullPath(Get("RUTA_LOG")),
            TempDirectory = Path.GetFullPath(Get("RUTA_TEMP")),
            Mask = Get("MASCARA", "*.BLK"),
            HeaderTemplatePath = data.TryGetValue("RUTA_PLANTILLA_CABECERA", out var h) && h.Length > 0 ? Path.GetFullPath(h) : null
        };
    }

    public void EnsureDirectories()
    {
        foreach (var p in new[] { InputDirectory, OutputDirectory, ProcessedDirectory, ReportDirectory, LogDirectory, TempDirectory })
            Directory.CreateDirectory(p);
    }
}

internal sealed class ParsedBlk
{
    public required List<LogicalRecord> Records { get; init; }
    public int PhysicalBlocks { get; init; }
}

internal sealed class LogicalRecord
{
    public required byte[] Data { get; init; }
    public required string Mti { get; init; }
    public int SourceOffset { get; init; }
}

internal static class BlkParser
{
    public static ParsedBlk Parse(byte[] bytes, Config cfg, BatchLogger logger)
    {
        if (bytes.Length == 0 || bytes.Length % 1014 != 0)
            throw new InvalidDataException($"BLK debe estar formado por bloques de 1014 bytes; recibido={bytes.Length}.");
        var blocks = bytes.Length / 1014;
        var stream = new List<byte>(blocks * 1012);
        for (var i = 0; i < blocks; i++)
        {
            var start = i * 1014;
            stream.AddRange(bytes.AsSpan(start, 1012).ToArray());
            if (bytes[start + 1012] != 0x40 || bytes[start + 1013] != 0x40)
                throw new InvalidDataException($"Relleno físico BLK no es 40 40 en bloque {i + 1}, offset {start + 1012}.");
        }

        // The historical reconstruction contract is a 4-byte record descriptor followed by its body.
        // Do not infer boundaries from MTI byte patterns inside record payloads.
        var records = new List<LogicalRecord>();
        var cursor = 0;
        while (cursor < stream.Count)
        {
            if (cursor + 4 > stream.Count)
                throw new InvalidDataException($"Descriptor BLK truncado en offset lógico {cursor}.");
            var length = ReadLength(stream, cursor);
            if (length <= 0 || cursor + 4 + length > stream.Count)
                throw new InvalidDataException($"Longitud lógica BLK inválida en offset {cursor}: {length}.");
            var body = stream.Skip(cursor + 4).Take(length).ToArray();
            var mti = DetectMti(body);
            records.Add(new LogicalRecord { Data = body, Mti = mti, SourceOffset = cursor });
            cursor = Align4(cursor + 4 + length);
            if (cursor > stream.Count)
                throw new InvalidDataException($"Alineamiento excede el flujo BLK en offset {cursor}.");
        }
        logger.Info($"BLK parseado: bloques={blocks}, registros={records.Count}");
        return new ParsedBlk { Records = records, PhysicalBlocks = blocks };
    }

    private static int ReadLength(List<byte> stream, int offset)
        => (stream[offset] << 24) | (stream[offset + 1] << 16) | (stream[offset + 2] << 8) | stream[offset + 3];

    private static string DetectMti(byte[] body)
    {
        if (body.Length >= 4)
        {
            var s = Encoding.ASCII.GetString(body, 0, 4);
            if (s.All(char.IsDigit)) return s;
        }
        return "????";
    }
    private static int Align4(int value) => (value + 3) & ~3;
}

internal static class EbcWriter
{
    public static byte[] Build(byte[] header, IReadOnlyList<LogicalRecord> records)
    {
        using var ms = new MemoryStream();
        ms.Write(header);
        foreach (var record in records)
        {
            WriteDescriptor(ms, record.Data.Length);
            ms.Write(record.Data);
            while ((ms.Position & 3) != 0) ms.WriteByte(0x40);
        }
        return ms.ToArray();
    }

    private static void WriteDescriptor(Stream stream, int length)
    {
        if (length > 0xFFFFFF) throw new InvalidDataException($"Registro supera longitud descriptor 24-bit: {length}");
        stream.WriteByte(0x40);
        stream.WriteByte((byte)((length >> 16) & 0xff));
        stream.WriteByte((byte)((length >> 8) & 0xff));
        stream.WriteByte((byte)(length & 0xff));
    }
}

internal static class EbcHeader
{
    // Header template is explicitly supplied after the initial EBC structure has been verified.
    // This prevents fabricating unknown constant bytes or timestamp field offsets.
    public static byte[] Build(string? templatePath, DateTime now, BatchLogger logger)
    {
        if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath))
            throw new InvalidDataException("No se ha configurado una plantilla EBC de cabecera verificada (RUTA_PLANTILLA_CABECERA).");
        var bytes = File.ReadAllBytes(templatePath);
        if (bytes.Length < 128)
            throw new InvalidDataException("La plantilla EBC no contiene 128 bytes de cabecera.");
        var header = bytes.AsSpan(0, 128).ToArray();
        logger.Info("Cabecera EBC: se utilizó plantilla binaria verificada; no se modificaron campos temporales.");
        return header;
    }
}

internal sealed class FileResult
{
    public string InputFile { get; set; } = "";
    public string Status { get; set; } = "";
    public string? OutputFile { get; set; }
    public string? ProcessedFile { get; set; }
    public int InputBytes { get; set; }
    public int OutputBytes { get; set; }
    public int PhysicalBlocks { get; set; }
    public int LogicalRecords { get; set; }
    public int OutputRecords { get; set; }
    public int Mti1240 { get; set; }
    public int Mti1644 { get; set; }
    public int MtiOther { get; set; }
    public string Sha256 { get; set; } = "";
    public string OutputSha256 { get; set; } = "";
    public DateTime Started { get; set; }
    public DateTime Ended { get; set; }
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public List<ValidationResult> Validations { get; } = new();
}
internal sealed record ValidationResult(string Name, string Status, string Detail);

internal sealed class BatchLogger
{
    private readonly StreamWriter _writer;
    public BatchLogger(string folder, string runId)
    {
        _writer = new StreamWriter(Path.Combine(folder, $"MCT112REC_{runId}.LOG"), false, new UTF8Encoding(false)) { AutoFlush = true };
    }
    public void Info(string message) => _writer.WriteLine($"{DateTime.Now:O} INFO  {message}");
    public void Error(string message) => _writer.WriteLine($"{DateTime.Now:O} ERROR {message}");
    public void Close() => _writer.Dispose();
}

internal static class ReportWriter
{
    public static void Write(string folder, string runId, DateTime started, DateTime ended, IReadOnlyList<FileResult> files, string status)
    {
        var report = new
        {
            Version = "1.0.0",
            RunId = runId,
            Started = started,
            Ended = ended,
            BatchStatus = status,
            Totals = new { Files = files.Count, Validated = files.Count(f => f.Status == "VALIDADO"), Observed = files.Count(f => f.Status == "OBSERVADO"), Rejected = files.Count(f => f.Status == "RECHAZADO"), Blocks = files.Sum(f => f.PhysicalBlocks), Records = files.Sum(f => f.LogicalRecords), T1240 = files.Sum(f => f.Mti1240), T1644 = files.Sum(f => f.Mti1644) },
            Files = files
        };
        // JSON executive report is used as the dependency-free baseline; xlsx output will be added after EPPlus/ClosedXML policy is chosen.
        File.WriteAllText(Path.Combine(folder, $"MCT112REC_{runId}_RESUMEN.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }
}
