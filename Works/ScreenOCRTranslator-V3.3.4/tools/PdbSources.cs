// 2026-12-10 Steve Peng：重用N02 PdbSources的Portable PDB逐檔checksum核對，僅用標準函式庫。
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
internal static class PdbSources
{
    static int Main(string[] args)
    {
        using var input=File.OpenRead(args[0]);
        using var provider=MetadataReaderProvider.FromPortablePdbStream(input);
        var reader=provider.GetMetadataReader();var documents=new List<object>();bool passed=true;
        foreach(var handle in reader.Documents)
        {
            var doc=reader.GetDocument(handle);string path=reader.GetString(doc.Name);
            var expected=reader.GetBlobBytes(doc.Hash);var algorithm=reader.GetGuid(doc.HashAlgorithm);
            byte[] actual=File.Exists(path)?algorithm==new Guid("8829d00f-11b8-4213-878b-770e8597ac16")?
                SHA256.HashData(File.ReadAllBytes(path)):algorithm==new Guid("ff1816ec-aa5e-4d10-87f7-6f4963833460")?
                SHA1.HashData(File.ReadAllBytes(path)):Array.Empty<byte>():Array.Empty<byte>();
            bool match=expected.Length>0&&actual.SequenceEqual(expected);passed&=match;
            documents.Add(new{path,algorithm,expected=Convert.ToHexString(expected),actual=Convert.ToHexString(actual),match});
        }
        using var peInput=File.OpenRead(args[1]);using var pe=new PEReader(peInput);var meta=pe.GetMetadataReader();
        var module=meta.GetModuleDefinition();var assembly=meta.GetAssemblyDefinition();
        var result=new{at=DateTimeOffset.Now,dll=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[1]))),
            pdb=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[0]))),version=assembly.Version.ToString(),
            mvid=meta.GetGuid(module.Mvid),machine=pe.PEHeaders.CoffHeader.Machine.ToString(),documents,passed,
            scope="Actual Portable PDB byte checksums and PE metadata; not GUI, game, API or release acceptance"};
        File.WriteAllText(args[2],JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine(JsonSerializer.Serialize(new{result.dll,result.version,result.mvid,documents=documents.Count,passed}));
        return passed?0:1;
    }
}
