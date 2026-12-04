using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NbtReady;
public sealed class SessionLog : IDisposable
{
    public string Folder { get; }
    private readonly object gate = new();
    private readonly StreamWriter writer;
    private readonly StreamWriter human;
    public event Action<string>? Written;
    public static string Redact(string text) => Regex.Replace(text,
        @"(?im)\b(password|passwd|passphrase|密码)\s*[:=]\s*[^\r\n]+", "$1=[REDACTED]");
    public SessionLog(string? root=null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NBTReadyTest","logs");
        Folder=Path.Combine(root,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Folder);
        writer=new StreamWriter(Path.Combine(Folder,"events.jsonl"),false,new UTF8Encoding(false)){AutoFlush=true};
        human=new StreamWriter(Path.Combine(Folder,"operations.log"),false,new UTF8Encoding(false)){AutoFlush=true};
        Write("session","日志已开始；版本 0.1.0；实车补发尚未验证。",new{app="NBT Ready Test",version="0.1.0",os=Environment.OSVersion.ToString()});
    }
    public void Write(string phase,string message,object? details=null)
    {
        message=Redact(message);
        string line=JsonSerializer.Serialize(new{time=DateTimeOffset.Now,phase,message,details=Scrub(JsonSerializer.SerializeToElement(details))});
        string readable=$"{DateTimeOffset.Now:O} [{phase}] {message}";
        lock(gate){writer.WriteLine(line);human.WriteLine(readable);}
        Written?.Invoke(readable);
    }
    private static object? Scrub(JsonElement e)=>e.ValueKind switch
    {
        JsonValueKind.Object=>e.EnumerateObject().ToDictionary(x=>x.Name,x=>Regex.IsMatch(x.Name,@"(?i)^(password|passwd|passphrase|private_key|密码)$")?(object?)"[REDACTED]":Scrub(x.Value)),
        JsonValueKind.Array=>e.EnumerateArray().Select(Scrub).ToArray(),
        JsonValueKind.String=>Redact(e.GetString()??""),
        JsonValueKind.Null or JsonValueKind.Undefined=>null,
        _=>e.Clone()
    };
    public void Save(string name,string text)
    {
        if(name!=Path.GetFileName(name)||!Regex.IsMatch(name,@"^[a-zA-Z0-9_.-]+\.(txt|json|jsonl)$"))throw new ArgumentException("Invalid log name");
        if(name.EndsWith(".json"))
        {
            try{text=JsonSerializer.Serialize(Scrub(JsonDocument.Parse(text).RootElement),new JsonSerializerOptions{WriteIndented=true});}
            catch(JsonException){text=Redact(text);}
        }
        else if(name.EndsWith(".jsonl"))
            text=string.Join('\n',text.Split('\n').Select(s=>{try{return JsonSerializer.Serialize(Scrub(JsonDocument.Parse(s).RootElement));}catch(JsonException){return Redact(s);}}));
        else text=Redact(text);
        lock(gate)File.WriteAllText(Path.Combine(Folder,name),text,new UTF8Encoding(false));
    }
    public void Export(string output)
    {
        lock(gate)
        {
            writer.Flush();human.Flush();
            using var zip=ZipFile.Open(output,ZipArchiveMode.Create);
            foreach(string path in Directory.EnumerateFiles(Folder))
                if(Path.GetExtension(path) is ".txt" or ".json" or ".jsonl" or ".log")zip.CreateEntryFromFile(path,Path.GetFileName(path),CompressionLevel.Optimal);
        }
        Write("export","诊断日志 ZIP 已导出。",new{file=Path.GetFileName(output)});
    }
    public void Dispose(){lock(gate){writer.Dispose();human.Dispose();}}
}
