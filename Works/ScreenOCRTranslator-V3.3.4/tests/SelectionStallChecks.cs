// 2026-12-10 Steve Peng：重現具名框選在API進行中留下savingNamedRegion，完成後永久鎖住操作。
// 用真實Form1按鈕／擷取／佇列；只替換外部HTTP。不是自然遊玩或實體控制器驗收。
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using ScreenOCRTranslator;

class SelectionStallChecks
{
    const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [STAThread] static int Main(string[] args)
    {
        string output=Path.GetFullPath(args[0]);Directory.CreateDirectory(output);
        string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Form1).Assembly.Location)));
        var deadline=DateTimeOffset.Parse(Environment.GetEnvironmentVariable("SCREENOCR_OFFSCREEN_UNTIL")??throw new Exception("Explicit PC deadline required"));
        if(DateTimeOffset.Now>=deadline)throw new Exception("Deadline expired");
        Application.EnableVisualStyles();var results=new List<object>();
        void Check(string name,bool pass,string detail=""){results.Add(new{name,pass,detail});Console.WriteLine((pass?"PASS ":"FAIL ")+name+" "+detail);}
        void Pump(Func<bool> done,int ms=7000){var timer=Stopwatch.StartNew();while(!done()&&timer.ElapsedMilliseconds<ms&&DateTimeOffset.Now<deadline){Application.DoEvents();Thread.Sleep(10);}Application.DoEvents();}
        var right=Screen.AllScreens.OrderByDescending(s=>s.Bounds.Left).First();
        foreach(bool reframe in new[]{args[1]=="reframe"})foreach(string outcome in new[]{args[2]})
        {
            string id=(reframe?"reframe":"new")+"_"+outcome;
            using var source=new Source {Text="Selection stall controlled source",StartPosition=FormStartPosition.Manual,Location=new Point(right.WorkingArea.Left+20,right.WorkingArea.Top+20),ClientSize=new Size(820,300)};
            source.Show();Application.DoEvents();
            using var form=new Form1(Path.Combine(output,id)){StartPosition=FormStartPosition.Manual,Location=new Point(right.WorkingArea.Right-850,right.WorkingArea.Top+20)};
            form.Show();Application.DoEvents();
            object Get(string n)=>typeof(Form1).GetField(n,Hidden).GetValue(form);
            void Set(string n,object v)=>typeof(Form1).GetField(n,Hidden).SetValue(form,v);
            object Call(string n,params object[] v)=>typeof(Form1).GetMethod(n,Hidden).Invoke(form,v);
            bool Idle()=>!(bool)Get("savedWorkDraining");
            ((CheckBox)Get("automaticHints")).Checked=false;
            Call("LoadModelOptions");foreach(DictionaryEntry item in (IDictionary)Get("providerEnabled"))((CheckBox)item.Value).Checked=item.Key.ToString()=="OpenAI";
            ((TextBox)Get("txtApiKey_OpenAI")).Text="controlled-only";var models=(ComboBox)Get("cmbModel_OpenAI");models.Items.Add("controlled");models.SelectedItem="controlled";
            Call("LoadGameProfiles");var document=(ProfileDocument)Get("profileDocument");var game=new GameProfile{Name="Selection stall isolated"};
            uint dpi=(uint)typeof(WindowCaptureSource).GetMethod("GetDpiForWindow",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[]{source.Handle});
            var region=new TranslationRegion{Name="對話01",ManualContentType="對話",Enabled=true,Bounds=ProfileGeometry.ToRelative(new Rectangle(10,10,500,150),source.ClientRectangle),ManualClientWidth=820,ManualClientHeight=300,ManualSelectionWidth=500,ManualSelectionHeight=150,ManualDpi=dpi};
            game.Regions.Add(region);document.Profiles.Add(game);Call("RefreshSavedGames",game.Id,region.Id);
            Set("boundGameWindow",WindowCaptureSource.Describe(source.Handle));Set("boundGameId",game.Id);Set("boundGameStarted",Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks);Call("ActivateSavedRegion");
            ((TabControl)Get("toolPages")).SelectedTab=(TabPage)Get("gameTranslationPage");Application.DoEvents();
            var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int calls=0;bool held=true;
            using var http=new HttpClient(new Fake(async(_,token)=>{calls++;if(held)await gate.Task.WaitAsync(token);return new HttpResponseMessage(outcome=="failure"&&held?HttpStatusCode.InternalServerError:HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"受控有效譯文\"},\"finish_reason\":\"stop\"}]}",Encoding.UTF8,"application/json")};}));
            Set("imageTranslationService",new ImageTranslationService(openAiHttp:http));
            void Focus(){source.Activate();SetForegroundWindow(source.Handle);Pump(()=>GetForegroundWindow()==source.Handle,30000);if(GetForegroundWindow()!=source.Handle)throw new Exception("INVALID TEST: own source lacks focus");}
            try
            {
                Focus();bool accepted=(bool)Call("CaptureSavedWork","selection-stall-repro",true);Pump(()=>calls==1);
                Check(id+"_API_held",accepted&&calls==1&&!Idle());
                if(reframe)Call("StartNamedRegionSelection",true);
                else Descendants(form).OfType<Button>().Single(b=>b.Text=="新增區域").PerformClick();
                Application.DoEvents();
                Check(id+"_busy_selection_leaves_no_partial_flags",!(bool)Get("savingNamedRegion")&&!(bool)Get("preparingLockedRegion")&&Get("activeSelector")==null,
                    $"saving={Get("savingNamedRegion")};preparing={Get("preparingLockedRegion")};selector={Get("activeSelector")!=null}");
                if(outcome=="cancel")((CancellationTokenSource)Get("requestCancellation")).Cancel();else gate.TrySetResult();
                Pump(Idle);held=false;
                Check(id+"_controls_recover",Idle()&&((Control)Get("savedRegionTools")).Enabled&&((Button)Get("btnCapture")).Enabled,
                    $"idle={Idle()};tools={((Control)Get("savedRegionTools")).Enabled}");
                Focus();Check(id+"_next_translation_accepted",(bool)Call("CaptureSavedWork","selection-stall-followup",true));Pump(Idle);
                Focus();
                Call("StartNamedRegionSelection",reframe);Application.DoEvents();
                var selector=Get("activeSelector") as Form;
                Check(id+"_idle_selection_can_open",selector is {Visible:true,IsDisposed:false});
                selector?.Close();Application.DoEvents();
                Check(id+"_selection_cancel_restores_controls",Get("activeSelector")==null&&!(bool)Get("savingNamedRegion")&&!(bool)Get("preparingLockedRegion")&&((Control)Get("savedRegionTools")).Enabled);
            }
            finally
            {
                held=false;gate.TrySetResult();Pump(Idle);
                File.WriteAllText(Path.Combine(output,"result.json"),JsonSerializer.Serialize(new{scope="Controlled product capture/queue and real New button; reframe same-handler component check. Fake HTTP; not natural gameplay or physical controller. Host exits after draining, avoiding unrelated legacy Reader Dispose during multi-form fixture teardown.",dll_sha256=hash,checks=results,real_http=0},new JsonSerializerOptions{WriteIndented=true}));
                Environment.Exit(results.Count!=6||results.Any(x=>!(bool)x.GetType().GetProperty("pass").GetValue(x))?1:0);
            }
        }
        File.WriteAllText(Path.Combine(output,"result.json"),JsonSerializer.Serialize(new{scope="Controlled WinForms product path, actual capture/queue and New button; reframe direct same-handler check; fake HTTP only",dll_sha256=hash,checks=results,real_http=0},new JsonSerializerOptions{WriteIndented=true}));
        return results.Any(x=>!(bool)x.GetType().GetProperty("pass").GetValue(x))?1:0;
    }
    static IEnumerable<Control> Descendants(Control parent){foreach(Control c in parent.Controls){yield return c;foreach(var nested in Descendants(c))yield return nested;}}
    sealed class Source:Form{protected override void OnPaint(PaintEventArgs e){e.Graphics.Clear(Color.Black);using var f=new Font("Microsoft JhengHei UI",16);e.Graphics.DrawString("新しい会話です。\n次の翻訳を続けます。",f,Brushes.White,20,20);}}
    sealed class Fake(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler{protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>send(request,token);}
}
