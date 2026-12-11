using System.Drawing;using System.Net;using System.Reflection;using System.Text;using System.Text.Json;using System.Windows.Forms;using ScreenOCRTranslator;
class DesktopCacheChecks
{
 const BindingFlags H=BindingFlags.Instance|BindingFlags.NonPublic;
 [STAThread]static int Main(string[] a)
 {
  Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);Application.EnableVisualStyles();Directory.CreateDirectory(a[1]);
  if(!System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(typeof(Form1).Assembly.Location)).SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(a[0],"ScreenOCRTranslator.dll")))))throw new Exception("Wrong product DLL");
  using var form=new Form1(Path.Combine(a[1],"isolated-data"));_=form.Handle;
  SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
  void Set(string n,object? v)=>typeof(Form1).GetField(n,H)!.SetValue(form,v);
  object Call(string n,params object?[] v)=>typeof(Form1).GetMethod(n,H)!.Invoke(form,v)!;
  int calls=0;using var http=new HttpClient(new Fake(()=>++calls));Set("imageTranslationService",new ImageTranslationService(openAiHttp:http));
  var credentials=new[]{new LlmCredential{Provider=LlmProvider.OpenAI,ApiKey="controlled-only",Model="controlled",BaseUrl="https://api.openai.com/v1",DisplayName="OpenAI"}};
  var screen=Screen.AllScreens.OrderByDescending(s=>s.Bounds.Left).First();var rect=new Rectangle(screen.Bounds.Left+20,screen.Bounds.Top+20,380,120);
  var originType=typeof(Form1).GetNestedType("ManualCaptureOrigin",BindingFlags.NonPublic)!;
  var checks=new List<object>();void Check(string name,bool pass){checks.Add(new{name,pass});Console.WriteLine(name+": "+pass);}
  Bitmap Frame(string text,int y=0){var b=new Bitmap(380,120);using var g=Graphics.FromImage(b);g.Clear(Color.Black);using var font=new Font("Arial",20);g.DrawString(text,font,Brushes.White,18,25+y);return b;}
  GeminiClient.GeminiResult Get(Bitmap b,string id="manual-screen-snapshot",bool force=false)
  {
   Set("lastCaptureOrigin",Activator.CreateInstance(originType,DateTimeOffset.Now,null,null,null,id,rect));Set("forcePanelRequest",force);
   var task=(Task<GeminiClient.GeminiResult>)Call("TranslatePanelCachedAsync",b,credentials,"controlled",CancellationToken.None,(Action<bool>)(_=>{}));
   while(!task.IsCompleted){Application.DoEvents();Thread.Sleep(5);}return task.GetAwaiter().GetResult();
  }
  using var one=Frame("HP 80 is safe");using var shift=Frame("HP 80 is safe",2);using var changed=Frame("HP 30 is safe");
  var first=Get(one);int before=calls;var exact=Get(one);Check("desktop_no_fake_game_ids_L1",calls==before&&exact.PanelCacheLayer=="L1");
  var fuzzy=Get(shift);Check("desktop_native_2px_L2",calls==before&&fuzzy.PanelCacheLayer=="L2");
  Get(changed);Check("desktop_number_change_misses",calls==before+1);
  before=calls;Get(one,force:true);Check("desktop_Force_bypasses_cache",calls==before+1);
  before=calls;Get(one,"unattributed-source");Get(one,"unattributed-source");Check("unattributed_source_not_promoted",calls==before+2);
  File.WriteAllText(Path.Combine(a[1],"result.json"),JsonSerializer.Serialize(new{scope="product cache eligibility module; explicit full desktop ROI, fake HTTP, no hotkey/GUI acceptance",checks,calls,real_http=0},new JsonSerializerOptions{WriteIndented=true}));
  return checks.All(c=>(bool)c.GetType().GetProperty("pass")!.GetValue(c)!)?0:1;
 }
 sealed class Fake(Func<int> tick):HttpMessageHandler{protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){tick();return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"桌面測試譯文\"},\"finish_reason\":\"stop\"}]}",Encoding.UTF8,"application/json")});}}
}
