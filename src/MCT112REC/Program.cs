using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClosedXML.Excel;

namespace MCT112REC;

internal static class Program
{
    private const int PhysicalBlock = 1014, UsefulBlock = 1012, HeaderSize = 128;
    private static int Main(string[] args)
    {
        BatchLogger? log = null;
        try
        {
            string app = AppContext.BaseDirectory;
            string cfgPath = Path.GetFullPath(Path.Combine(app, "..", "CONFIG", "MCT112REC.CFG"));
            string? oneFile = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) cfgPath = Path.GetFullPath(args[++i]);
                else if (args[i].Equals("--file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) oneFile = args[++i];
                else if (!args[i].StartsWith("--")) oneFile = args[i];
            }
            if (!File.Exists(cfgPath)) throw new FileNotFoundException("No existe MCT112REC.CFG.", cfgPath);
            Config cfg = Config.Load(cfgPath);
            cfg.CreateFolders();
            string runId = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8];
            DateTime started = DateTime.Now;
            log = new BatchLogger(cfg.LogDir, runId);
            log.Info($"MCT112REC v1.0.0 | RUN_ID={runId}");
            log.Info($"Configuración={cfgPath}");
            log.Info($"Rutas INPUT={cfg.InputDir}; OUTPUT={cfg.OutputDir}; PROCESADOS={cfg.ProcessedDir}; REPORTS={cfg.ReportDir}; LOGS={cfg.LogDir}; TEMP={cfg.TempDir}");

            string[] files = oneFile == null
                ? Directory.GetFiles(cfg.InputDir, cfg.Mask, SearchOption.TopDirectoryOnly)
                    .Where(x => Path.GetExtension(x).Equals(".BLK", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
                : new[] { Path.IsPathRooted(oneFile) ? oneFile : Path.Combine(cfg.InputDir, oneFile) };
            if (files.Any(x => !File.Exists(x))) throw new FileNotFoundException("No existe el BLK solicitado.", files.First(x => !File.Exists(x)));
            var results = new List<FileResult>();
            foreach (string path in files) results.Add(ProcessOne(path, cfg, runId, log));
            string batchStatus = results.Any(x => x.Status != "VALIDADO") ? "OBSERVADO" : "VALIDADO";
            DateTime ended = DateTime.Now;
            log.Info($"Resumen lote: archivos={results.Count}; VALIDADO={results.Count(x => x.Status == "VALIDADO")}; OBSERVADO={results.Count(x => x.Status == "OBSERVADO")}; RECHAZADO={results.Count(x => x.Status == "RECHAZADO")}; estado={batchStatus}");
            ReportWriter.Write(cfg.ReportDir, runId, started, ended, batchStatus, results);
            log.Info($"Excel generado=MCT112REC_{runId}.xlsx");
            log.Info($"Fin={ended:O}");
            log.Close(); log = null;
            return batchStatus == "VALIDADO" ? 0 : 1;
        }
        catch (Exception ex)
        {
            log?.Error("ERROR DE LOTE: " + ex);
            log?.Close();
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static FileResult ProcessOne(string path, Config cfg, string runId, BatchLogger log)
    {
        DateTime start = DateTime.Now;
        var r = new FileResult { InputFile = Path.GetFileName(path), Started = start, Status = "RECHAZADO" };
        string? tmp = null;
        try
        {
            byte[] source = File.ReadAllBytes(path);
            r.InputBytes = source.Length;
            r.InputSha256 = HexSha(source);
            log.Info($"INICIO ARCHIVO={r.InputFile}; bytes={r.InputBytes}; SHA256={r.InputSha256}; fecha={start:O}");
            ParsedBlk parsed = BlkParser.Parse(source, log);
            r.Blocks = parsed.Blocks; r.Records = parsed.Records.Count;
            r.Mti1240 = parsed.Records.Count(x => x.Mti == "1240");
            r.Mti1644 = parsed.Records.Count(x => x.Mti == "1644");
            r.MtiOther = r.Records - r.Mti1240 - r.Mti1644;
            byte[] header = EbcHeader.Build(DateTime.Now);
            byte[] output = EbcWriter.Build(header, parsed.Records);
            r.OutputBytes = output.Length; r.OutputSha256 = HexSha(output);
            string stem = Path.GetFileNameWithoutExtension(path);
            string outName = $"{stem}_{runId}.EBC";
            tmp = Path.Combine(cfg.TempDir, outName + ".tmp");
            string final = Path.Combine(cfg.OutputDir, outName);
            if (File.Exists(final) || File.Exists(tmp)) throw new IOException("El nombre de salida ya existe; no se sobrescribe.");
            File.WriteAllBytes(tmp, output);
            byte[] persisted = File.ReadAllBytes(tmp);
            if (!persisted.AsSpan().SequenceEqual(output)) throw new InvalidDataException("La lectura del temporal no coincide.");
            EbcWriter.Validate(persisted, header, parsed.Records, r);
            File.Move(tmp, final, false); tmp = null;
            r.OutputFile = outName;
            try
            {
                string processedName = $"{stem}_{runId}.BLK";
                string processed = Path.Combine(cfg.ProcessedDir, processedName);
                if (File.Exists(processed)) throw new IOException("El BLK de destino ya existe.");
                File.Move(path, processed, false);
                r.ProcessedFile = processedName; r.Status = "VALIDADO";
            }
            catch (Exception moveError)
            {
                r.Status = "OBSERVADO";
                r.Warnings.Add("EBC validado y publicado, pero BLK no movido a PROCESADOS: " + moveError.Message);
                log.Error(r.Warnings[^1]);
            }
            r.Checks.Add(new CheckResult("SHA-256 de entrada", "OK", "Hash calculado y registrado."));
            r.Checks.Add(new CheckResult("Estructura BLK", "OK", $"{r.Blocks} bloques; {r.Records} registros."));
            r.Checks.Add(new CheckResult("Registros EBC", "OK", "Longitudes, contenido y orden comparados contra BLK."));
            r.Checks.Add(new CheckResult("Relleno EBC", "OK", "Bytes 00 hasta alineamiento de 4 bytes."));
            log.Info($"VALIDACIONES archivo={r.InputFile}: bloques={r.Blocks}; registros={r.Records}; MTI1240={r.Mti1240}; MTI1644={r.Mti1644}; otros={r.MtiOther}; EBC_bytes={r.OutputBytes}; EBC_SHA256={r.OutputSha256}");
        }
        catch (Exception ex)
        {
            r.Status = "RECHAZADO"; r.Errors.Add(ex.Message);
            log.Error($"RECHAZADO archivo={r.InputFile}; detalle={ex}");
            if (tmp != null && File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
        }
        r.Ended = DateTime.Now;
        log.Info($"FIN ARCHIVO={r.InputFile}; estado={r.Status}; duración_seg={(r.Ended-r.Started).TotalSeconds:F3}");
        return r;
    }

    internal static string HexSha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
}

internal sealed class Config
{
    public string InputDir { get; init; } = ""; public string OutputDir { get; init; } = "";
    public string ProcessedDir { get; init; } = ""; public string ReportDir { get; init; } = "";
    public string LogDir { get; init; } = ""; public string TempDir { get; init; } = "";
    public string Mask { get; init; } = "*.BLK";
    public static Config Load(string path)
    {
        var d = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in File.ReadLines(path, Encoding.UTF8))
        {
            string s=raw.Trim(); if (s.Length==0 || s.StartsWith(';') || s.StartsWith('#') || s.StartsWith('[')) continue;
            int p=s.IndexOf('='); if(p>0)d[s[..p].Trim()]=s[(p+1)..].Trim().Trim('"');
        }
        string Get(string k) => d.TryGetValue(k,out string? v) && v.Length>0 ? v : throw new InvalidDataException($"Falta parámetro CFG: {k}");
        return new Config {
            InputDir=Path.GetFullPath(Get("RUTA_BLK")), OutputDir=Path.GetFullPath(Get("RUTA_EBC")),
            ProcessedDir=Path.GetFullPath(Get("RUTA_BLK_PROCESADOS")), ReportDir=Path.GetFullPath(Get("RUTA_EXCEL")),
            LogDir=Path.GetFullPath(Get("RUTA_LOG")), TempDir=Path.GetFullPath(Get("RUTA_TEMP")),
            Mask=d.TryGetValue("MASCARA",out string? m) ? m : "*.BLK"
        };
    }
    public void CreateFolders() { foreach(var p in new[]{InputDir,OutputDir,ProcessedDir,ReportDir,LogDir,TempDir}) Directory.CreateDirectory(p); }
}

internal sealed record LogicalRecord(byte[] Data, string Mti, int SourceOffset);
internal sealed record ParsedBlk(List<LogicalRecord> Records, int Blocks);

internal static class BlkParser
{
    public static ParsedBlk Parse(byte[] source, BatchLogger log)
    {
        if (source.Length==0 || source.Length%1014!=0)
            throw new InvalidDataException($"Longitud BLK no es múltiplo de 1014: {source.Length}.");
        int blocks=source.Length/1014;
        using var ms = new MemoryStream(blocks*1012);
        for(int i=0;i<blocks;i++)
        {
            int p=i*1014;
            if(source[p+1012]!=0x40 || source[p+1013]!=0x40)
                throw new InvalidDataException($"Filler físico distinto de 40 40 en bloque {i+1}, offset {p+1012}.");
            ms.Write(source,p,1012);
        }
        byte[] stream=ms.ToArray();
        var records=new List<LogicalRecord>();
        int offset=0;
        while(offset+4<=stream.Length)
        {
            uint length=(uint)((stream[offset]<<24)|(stream[offset+1]<<16)|(stream[offset+2]<<8)|stream[offset+3]);
            if(length==0) break;
            if(length>32756 || offset+4L+length>stream.Length)
                throw new InvalidDataException($"Descriptor BLK inválido en offset {offset}; longitud={length}.");
            byte[] body=stream.AsSpan(offset+4,(int)length).ToArray();
            records.Add(new LogicalRecord(body, DetectMti(body), offset));
            offset+=4+(int)length; // BLK records are contiguous; no per-record alignment.
        }
        if(records.Count==0) throw new InvalidDataException("No se encontraron registros en BLK.");
        // After the last logical record only zero termination/fill bytes are accepted.
        for(int i=offset;i<stream.Length;i++)
            if(stream[i]!=0x00 && stream[i]!=0x40)
                throw new InvalidDataException($"Dato no reconocido después del último registro BLK, offset lógico {i}, valor {stream[i]:X2}.");
        log.Info($"BLK: {blocks} bloques físicos, {records.Count} registros lógicos, fin_registros={offset}, bytes_relleno_final={stream.Length-offset}.");
        return new ParsedBlk(records,blocks);
    }
    private static string DetectMti(byte[] b)
    {
        if(b.Length<4)return "????";
        Span<char> chars=stackalloc char[4];
        for(int i=0;i<4;i++){ if(b[i]<0xF0||b[i]>0xF9)return "????"; chars[i]=(char)('0'+b[i]-0xF0); }
        return new string(chars);
    }
}

internal static class EbcHeader
{
    private const string TemplateHex = "3000007C0000000032363132303331323331333539313236313230333132333133353931003E0001000000000000000001000000000000007FF400000001000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000005800330200000000000000000000000000000000";
    public static byte[] Build(DateTime now)
    {
        byte[] h=Convert.FromHexString(TemplateHex);
        if(h.Length!=128)throw new InvalidDataException("Plantilla interna de cabecera no tiene 128 bytes.");
        string ts=now.ToString("yyMMddHHmmssff",CultureInfo.InvariantCulture);
        byte[] tb=Encoding.ASCII.GetBytes(ts);
        tb.CopyTo(h,8); tb.CopyTo(h,22);
        return h;
    }
}

internal static class EbcWriter
{
    public static byte[] Build(byte[] header,IReadOnlyList<LogicalRecord> records)
    {
        using var ms=new MemoryStream(); ms.Write(header);
        foreach(var r in records)
        {
            int n=r.Data.Length; if(n>0xFFFFFF)throw new InvalidDataException($"Registro excede longitud EBC de 24 bits: {n}.");
            ms.WriteByte(0x40); ms.WriteByte((byte)(n>>16)); ms.WriteByte((byte)(n>>8)); ms.WriteByte((byte)n);
            ms.Write(r.Data);
            while((ms.Position&3)!=0)ms.WriteByte(0x00);
        }
        return ms.ToArray();
    }
    public static void Validate(byte[] ebc,byte[] header,IReadOnlyList<LogicalRecord> records,FileResult result)
    {
        if(ebc.Length<128 || !ebc.AsSpan(0,128).SequenceEqual(header))throw new InvalidDataException("Cabecera EBC difiere de la generada.");
        int pos=128;
        for(int i=0;i<records.Count;i++)
        {
            if(pos+4>ebc.Length || ebc[pos]!=0x40)throw new InvalidDataException($"Descriptor EBC inválido en registro {i+1}, offset {pos}.");
            int n=(ebc[pos+1]<<16)|(ebc[pos+2]<<8)|ebc[pos+3];
            if(n!=records[i].Data.Length)throw new InvalidDataException($"Longitud EBC distinta en registro {i+1}: {n} vs {records[i].Data.Length}.");
            pos+=4;
            if(pos+n>ebc.Length || !ebc.AsSpan(pos,n).SequenceEqual(records[i].Data))
                throw new InvalidDataException($"Contenido/orden EBC difiere del BLK en registro {i+1}.");
            pos+=n;
            while((pos&3)!=0){if(pos>=ebc.Length||ebc[pos]!=0x00)throw new InvalidDataException($"Padding EBC no es 00 en offset {pos}.");pos++;}
        }
        if(pos!=ebc.Length)throw new InvalidDataException($"Bytes sobrantes en EBC: offset final {pos}, tamaño {ebc.Length}.");
        result.Checks.Add(new CheckResult("Cabecera 128 bytes","OK","Constantes conservadas; campos temporales generados."));
        result.Checks.Add(new CheckResult("Cantidad y longitudes","OK",$"{records.Count} registros comparados."));
        result.Checks.Add(new CheckResult("Contenido y orden","OK","Comparación byte a byte de cada cuerpo BLK/EBC."));
        result.Checks.Add(new CheckResult("Padding EBC","OK","Relleno 00 verificado."));
    }
}

internal sealed class FileResult
{
    public string InputFile {get;set;}=""; public string Status {get;set;}="";
    public string? OutputFile {get;set;} public string? ProcessedFile {get;set;}
    public int InputBytes {get;set;} public int OutputBytes {get;set;} public int Blocks {get;set;} public int Records {get;set;}
    public int Mti1240 {get;set;} public int Mti1644 {get;set;} public int MtiOther {get;set;}
    public string InputSha256 {get;set;}=""; public string OutputSha256 {get;set;}="";
    public DateTime Started {get;set;} public DateTime Ended {get;set;}
    public List<string> Warnings {get;}=new(); public List<string> Errors {get;}=new(); public List<CheckResult> Checks {get;}=new();
}
internal sealed record CheckResult(string Name,string Status,string Detail);

internal sealed class BatchLogger
{
    private readonly StreamWriter w;
    public BatchLogger(string folder,string id){w=new StreamWriter(Path.Combine(folder,$"MCT112REC_{id}.LOG"),false,new UTF8Encoding(false)){AutoFlush=true};}
    public void Info(string s)=>w.WriteLine($"{DateTime.Now:O} INFO  {s}");
    public void Error(string s)=>w.WriteLine($"{DateTime.Now:O} ERROR {s}");
    public void Close()=>w.Dispose();
}

internal static class ReportWriter
{
    public static void Write(string folder,string runId,DateTime started,DateTime ended,string status,IReadOnlyList<FileResult> files)
    {
        using var wb=new XLWorkbook();
        var ws=wb.Worksheets.Add("Resumen Ejecutivo");
        ws.Cell(1,1).Value="MCT112REC v1.0.0 - Resumen del lote";
        ws.Cell(2,1).Value="Run ID";ws.Cell(2,2).Value=runId;
        ws.Cell(3,1).Value="Inicio";ws.Cell(3,2).Value=started;
        ws.Cell(4,1).Value="Fin";ws.Cell(4,2).Value=ended;
        ws.Cell(5,1).Value="Estado";ws.Cell(5,2).Value=status;
        string[] labels={"Archivos","Validados","Observados","Rechazados","Bloques físicos","Registros lógicos","MTI 1240","MTI 1644","Otros MTI"};
        long[] vals={files.Count,files.Count(x=>x.Status=="VALIDADO"),files.Count(x=>x.Status=="OBSERVADO"),files.Count(x=>x.Status=="RECHAZADO"),files.Sum(x=>x.Blocks),files.Sum(x=>x.Records),files.Sum(x=>x.Mti1240),files.Sum(x=>x.Mti1644),files.Sum(x=>x.MtiOther)};
        for(int i=0;i<labels.Length;i++){ws.Cell(7+i,1).Value=labels[i];ws.Cell(7+i,2).Value=vals[i];}
        Style(ws);

        var a=wb.Worksheets.Add("Archivos Procesados");
        string[] ah={"Archivo BLK","Estado","Bytes BLK","SHA-256 BLK","Bloques","Registros","MTI 1240","MTI 1644","Otros","Archivo EBC","Bytes EBC","SHA-256 EBC","BLK procesado","Inicio","Fin"};
        Header(a,ah);
        for(int i=0;i<files.Count;i++){var f=files[i];int r=i+2;a.Cell(r,1).Value=f.InputFile;a.Cell(r,2).Value=f.Status;a.Cell(r,3).Value=f.InputBytes;a.Cell(r,4).Value=f.InputSha256;a.Cell(r,5).Value=f.Blocks;a.Cell(r,6).Value=f.Records;a.Cell(r,7).Value=f.Mti1240;a.Cell(r,8).Value=f.Mti1644;a.Cell(r,9).Value=f.MtiOther;a.Cell(r,10).Value=f.OutputFile ?? "";a.Cell(r,11).Value=f.OutputBytes;a.Cell(r,12).Value=f.OutputSha256;a.Cell(r,13).Value=f.ProcessedFile ?? "";a.Cell(r,14).Value=f.Started;a.Cell(r,15).Value=f.Ended;}
        Style(a);

        var t=wb.Worksheets.Add("Tipos de Registros");Header(t,new[]{"Archivo","MTI 1240","MTI 1644","Otros","Total"});
        for(int i=0;i<files.Count;i++){var f=files[i];int r=i+2;t.Cell(r,1).Value=f.InputFile;t.Cell(r,2).Value=f.Mti1240;t.Cell(r,3).Value=f.Mti1644;t.Cell(r,4).Value=f.MtiOther;t.Cell(r,5).Value=f.Records;} Style(t);

        var vws=wb.Worksheets.Add("Validaciones");Header(vws,new[]{"Archivo","Control","Estado","Detalle"});int vr=2;
        foreach(var f in files)foreach(var c in f.Checks){vws.Cell(vr,1).Value=f.InputFile;vws.Cell(vr,2).Value=c.Name;vws.Cell(vr,3).Value=c.Status;vws.Cell(vr,4).Value=c.Detail;vr++;}
        foreach(var f in files)foreach(var e in f.Errors){vws.Cell(vr,1).Value=f.InputFile;vws.Cell(vr,2).Value="Error";vws.Cell(vr,3).Value="ERROR";vws.Cell(vr,4).Value=e;vr++;} Style(vws);

        var integ=wb.Worksheets.Add("Integridad");Header(integ,new[]{"Archivo","SHA-256 BLK","SHA-256 EBC","Bytes BLK","Bytes EBC","Registros BLK/EBC"});
        for(int i=0;i<files.Count;i++){var f=files[i];int r=i+2;integ.Cell(r,1).Value=f.InputFile;integ.Cell(r,2).Value=f.InputSha256;integ.Cell(r,3).Value=f.OutputSha256;integ.Cell(r,4).Value=f.InputBytes;integ.Cell(r,5).Value=f.OutputBytes;integ.Cell(r,6).Value=$"{f.Records}/{f.Records}";}Style(integ);

        var tr=wb.Worksheets.Add("Trazabilidad");Header(tr,new[]{"Archivo","Evento","Fecha/Hora","Detalle"});int rr=2;
        foreach(var f in files){tr.Cell(rr,1).Value=f.InputFile;tr.Cell(rr,2).Value="Inicio";tr.Cell(rr,3).Value=f.Started;tr.Cell(rr++,4).Value=$"Bytes={f.InputBytes}; SHA256={f.InputSha256}";tr.Cell(rr,1).Value=f.InputFile;tr.Cell(rr,2).Value="Fin";tr.Cell(rr,3).Value=f.Ended;tr.Cell(rr++,4).Value=$"Estado={f.Status}; EBC={f.OutputFile ?? "-"}; BLK={f.ProcessedFile ?? "-"}";}
        Style(tr);
        wb.SaveAs(Path.Combine(folder,$"MCT112REC_{runId}.xlsx"));
    }
    private static void Header(IXLWorksheet w,string[] h){for(int i=0;i<h.Length;i++)w.Cell(1,i+1).Value=h[i];w.Row(1).Style.Font.Bold=true;w.Row(1).Style.Fill.BackgroundColor=XLColor.LightBlue;w.SheetView.FreezeRows(1);w.Range(1,1,1,h.Length).SetAutoFilter();}
    private static void Style(IXLWorksheet w){w.Columns().AdjustToContents(8,60);w.SheetView.FreezeRows(1);}
}