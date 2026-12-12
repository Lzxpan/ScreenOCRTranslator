// 2026-12-09 Steve Peng: catches RGB caller flags bypassing the native-size grayscale wire contract.
using System.Drawing;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScreenOCRTranslator;

class WireChecks
{
    sealed class Capture : HttpMessageHandler
    {
        internal byte[] Wire;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var j=JObject.Parse(await request.Content.ReadAsStringAsync(token));
            string value=j.Descendants().OfType<JValue>().Where(v=>v.Type==JTokenType.String).Select(v=>(string)v).FirstOrDefault(v=>v.StartsWith("data:image/"))
                ?? (string)j.SelectToken("contents[0].parts[1].inlineData.data") ?? (string)j.SelectToken("messages[0].images[0]")
                ?? throw new InvalidOperationException("Unrecognized controlled wire image field");
            Wire=Convert.FromBase64String(value.StartsWith("data:")?value[(value.IndexOf(',')+1)..]:value);
            return new(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"有效譯文\"},\"finish_reason\":\"stop\"}],\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"有效譯文\"}]},\"finishReason\":\"STOP\"}],\"message\":{\"content\":\"有效譯文\"},\"done\":true}",Encoding.UTF8,"application/json")};
        }
    }
    static async Task<int> Main(string[] args)
    {
        string output=Path.GetFullPath(args[0]);Directory.CreateDirectory(output);DiagnosticLog.Current.Enabled=false;
        string loaded=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Form1).Assembly.Location)));
        if(args.Length>1 && loaded!=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[1]))))throw new InvalidOperationException("Wrong product DLL in test host");
        using var source=new Bitmap(64,48);for(int y=0;y<48;y++)for(int x=0;x<64;x++)source.SetPixel(x,y,Color.FromArgb(x*3,y*5,(x+y)*2%256));
        byte[] Original(){using var m=new MemoryStream();source.Save(m,System.Drawing.Imaging.ImageFormat.Png);return m.ToArray();}
        string original=Convert.ToHexString(SHA256.HashData(Original()));var rows=new List<object>();
        foreach(string provider in new[]{"OpenAI","Gemini","Ollama"})foreach(bool rgb in new[]{false,true})foreach(bool optimize in new[]{false,true})
        {
            using var handler=new Capture();using var http=new HttpClient(handler);
            var client=new OpenAiCompatibleClient("https://api.openai.com/v1","controlled-only","controlled","OpenAI",http);
            var r=provider=="Gemini"?await new GeminiClient("controlled-only","controlled",http).SendImageForOCRAndTranslateEx(source,prompt:"controlled",optimizeImage:optimize,preserveOriginalRgb:rgb):
                provider=="Ollama"?await new OllamaCloudClient("controlled-only","controlled",http).SendImageForOCRAndTranslateEx(source,prompt:"controlled",optimizeImage:optimize,preserveOriginalRgb:rgb):
                await client.SendImageForOCRAndTranslateEx(source,prompt:"controlled",optimizeImage:optimize,preserveOriginalRgb:rgb);
            using var m=new MemoryStream(handler.Wire);using var wire=new Bitmap(m);bool gray=true;var levels=new HashSet<int>();
            for(int y=0;y<wire.Height;y++)for(int x=0;x<wire.Width;x++){var c=wire.GetPixel(x,y);gray&=c.R==c.G&&c.G==c.B;levels.Add(c.R);}
            bool sameSize=wire.Size==source.Size,unchanged=Convert.ToHexString(SHA256.HashData(Original()))==original;
            rows.Add(new{provider,caller_rgb=rgb,optimize,gray,sameSize,levels=levels.Count,unchanged,pass=gray&&sameSize&&levels.Count>2&&unchanged&&r.HttpStatus==200});
            File.WriteAllBytes(Path.Combine(output,$"wire-{provider}-rgb{rgb}-opt{optimize}.png"),handler.Wire);
        }
        var result=new{scope="Actual product OpenAI HTTP serialization, fake transport only; both caller RGB/optimize flags; no actual provider or GUI acceptance",dll_sha256=loaded,rows,failed=rows.Count(r=>!(bool)r.GetType().GetProperty("pass").GetValue(r)),real_http=0};
        File.WriteAllText(Path.Combine(output,"result.json"),JsonConvert.SerializeObject(result,Formatting.Indented));Console.WriteLine(JsonConvert.SerializeObject(result));return result.failed==0?0:1;
    }
}
