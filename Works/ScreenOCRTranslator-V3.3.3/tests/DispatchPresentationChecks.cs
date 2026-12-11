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
using Newtonsoft.Json.Linq;
using ScreenOCRTranslator;

// 使用者原圖與真產品排隊／快取／Reader；只替換外部HTTP，不是自然遊玩驗收。
class DispatchPresentationChecks
{
    const BindingFlags H=BindingFlags.Instance|BindingFlags.NonPublic;
    [DllImport("user32.dll")]static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
    [STAThread] static void Main(string[] args)
    {
        Application.EnableVisualStyles(); Directory.CreateDirectory(args[1]);
        var paths=JsonSerializer.Deserialize<string[]>(File.ReadAllText(args[0]));
        using var a=new Bitmap(paths[0]);using var blink=new Bitmap(paths[1]);using var old=new Bitmap(paths[2]);using var frameA=new Bitmap(paths[3]);using var frameBattle=new Bitmap(paths[4]);
        if(args.Length>2 && args[2]=="selection")
        {
            var dr=new Rectangle(179,589,1097,321);var br=new Rectangle(182,716,1090,190);
            var dp=new Form1.RememberedPanelPlan("dialogue","dialogue",dr,dr.Size,false,Array.Empty<Form1.RememberedPanelFrame>()){ContentType="對話"};
            var bp=new Form1.RememberedPanelPlan("battle","battle",br,br.Size,false,Array.Empty<Form1.RememberedPanelFrame>()){ContentType="戰鬥"};
            var d=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{dp});var b=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{bp},"battle");var both=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{dp,bp},"battle");
            var npc=Form1.ChooseRememberedAutoPanel(frameA,new[]{dp,bp},"battle");
            var outside=bp with{Bounds=new Rectangle(181,716,1090,190)};
            var beyond=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{dp,outside},"battle",0);
            using var blank=new Bitmap(1387,988);
            var empty=Form1.ChooseRememberedAutoPanel(blank,new[]{dp,bp},"battle");
            var geometry=new List<object>();bool geometryPass=true;var full=d.Value.Bounds;
            void Geometry(string name,Rectangle roi,bool expectBattle)
            {
                var watch=Stopwatch.StartNew();var selected=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{dp,bp with{Bounds=roi,ReferenceSize=roi.Size}},"battle",5);
                bool pass=expectBattle?selected?.Id=="battle"&&selected?.Bounds==full:selected?.Id=="dialogue";
                geometryPass&=pass;geometry.Add(new{name,roi=roi.ToString(),selected=selected?.Id,complete_bounds=selected?.Bounds.ToString(),elapsed_ms=watch.Elapsed.TotalMilliseconds,pass});
            }
            Geometry("exact",full,true);
            for(int delta=1;delta<=5;delta++)foreach(int sign in new[]{-1,1})
            {
                int shift=delta*sign;Geometry($"horizontal_{shift}",new Rectangle(full.X+shift,full.Y,full.Width,full.Height),true);
                Geometry($"vertical_{shift}",new Rectangle(full.X,full.Y+shift,full.Width,full.Height),true);
                Geometry($"diagonal_{shift}",new Rectangle(full.X+shift,full.Y+shift,full.Width,full.Height),true);
                Geometry($"left_{shift}",Rectangle.FromLTRB(full.Left+shift,full.Top,full.Right,full.Bottom),true);
                Geometry($"top_{shift}",Rectangle.FromLTRB(full.Left,full.Top+shift,full.Right,full.Bottom),true);
                Geometry($"right_{shift}",Rectangle.FromLTRB(full.Left,full.Top,full.Right+shift,full.Bottom),true);
                Geometry($"bottom_{shift}",Rectangle.FromLTRB(full.Left,full.Top,full.Right,full.Bottom+shift),true);
            }
            Geometry("inset_left_6",Rectangle.FromLTRB(full.Left+6,full.Top,full.Right,full.Bottom),false);
            Geometry("inset_top_6",Rectangle.FromLTRB(full.Left,full.Top+6,full.Right,full.Bottom),false);
            Geometry("inset_right_6",Rectangle.FromLTRB(full.Left,full.Top,full.Right-6,full.Bottom),false);
            Geometry("inset_bottom_6",Rectangle.FromLTRB(full.Left,full.Top,full.Right,full.Bottom-6),false);
            var details=new{scope="Actual user video client; controlled ROI-boundary variations, not live gameplay",dialogue=d?.Bounds,battle=b?.Bounds,selected=both?.Id,selected_bounds=both?.Bounds,expected="battle",npc_remains_dialogue=npc?.Id=="dialogue",zero_tolerance_keeps_dialogue=beyond?.Id=="dialogue",no_text_rejected=empty==null,geometry,pass=geometryPass&&both?.Id=="battle"&&npc?.Id=="dialogue"&&beyond?.Id=="dialogue"&&empty==null};
            File.WriteAllText(Path.Combine(args[1],"result.json"),JsonSerializer.Serialize(details,new JsonSerializerOptions{WriteIndented=true}));Console.WriteLine(JsonSerializer.Serialize(details));Environment.Exit(details.pass?0:1);
        }
        var checks=new List<object>();int failed=0;string sha=Hash(File.ReadAllBytes(typeof(Form1).Assembly.Location));
        void Check(string name,bool pass,object evidence=null){checks.Add(new{name,pass,evidence});Console.WriteLine((pass?"PASS ":"FAIL ")+name);if(!pass)failed++;}
        var compare=RememberedDialogueMonitor.CompareBody(RememberedDialogueMonitor.ReadAt(a,new Point(185,592)),RememberedDialogueMonitor.ReadAt(blink,new Point(185,592)),5);
        var right=Screen.AllScreens.OrderByDescending(s=>s.Bounds.Left).First();
        var source=new Source{Text="V333 dispatch presentation controlled source",StartPosition=FormStartPosition.Manual,Location=new Point(right.Bounds.Left+5,right.Bounds.Top+5),ClientSize=new Size(1387,988)};
        source.Show();Application.DoEvents();
        var form=new Form1(Path.Combine(args[1],"data")){StartPosition=FormStartPosition.Manual,Location=new Point(right.Bounds.Right-840,right.Bounds.Top+25)};
        DiagnosticLog.Current=new DiagnosticLog(Path.Combine(args[1],"logs"));form.Show();Application.DoEvents();
        object Get(string n)=>typeof(Form1).GetField(n,H).GetValue(form);
        void Set(string n,object v)=>typeof(Form1).GetField(n,H).SetValue(form,v);
        object Call(string n,params object[] values)=>typeof(Form1).GetMethod(n,H).Invoke(form,values);
        void Pump(Func<bool> done,int ms=10000){var w=Stopwatch.StartNew();while(!done()&&w.ElapsedMilliseconds<ms){Application.DoEvents();Thread.Sleep(10);}Application.DoEvents();}
        bool Idle()=>!(bool)Get("savedWorkDraining");
        string Raw()=>(string)Get("gameTranslationRaw")??"";
        TranslationReaderForm Reader()=>Get("translationReader") as TranslationReaderForm;
        void Focus(){source.Activate();SetForegroundWindow(source.Handle);Pump(()=>GetForegroundWindow()==source.Handle,30000);if(GetForegroundWindow()!=source.Handle)throw new Exception("INVALID TEST foreground");}
        ((CheckBox)Get("automaticHints")).Checked=false;Call("LoadModelOptions");
        foreach(DictionaryEntry p in (IDictionary)Get("providerEnabled"))((CheckBox)p.Value).Checked=p.Key.ToString()=="OpenAI";
        ((TextBox)Get("txtApiKey_OpenAI")).Text="controlled-only";Call("LoadGameProfiles");
        var document=(ProfileDocument)Get("profileDocument");var game=new GameProfile{Name="V333 original-scene controlled",StableMs=250};
        var roi=new Rectangle(179,589,1097,321);uint dpi=(uint)typeof(WindowCaptureSource).GetMethod("GetDpiForWindow",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[]{source.Handle});
        TranslationRegion Region(string name,string category)=>new(){Name=name,ManualContentType=category,Enabled=true,ManualClientWidth=1387,ManualClientHeight=988,ManualDpi=dpi,ManualSelectionWidth=roi.Width,ManualSelectionHeight=roi.Height,Bounds=ProfileGeometry.ToRelative(roi,source.ClientRectangle)};
        var dialogue=Region("對話01","對話");var battle=Region("戰鬥01","戰鬥");game.Regions.AddRange(new[]{dialogue,battle});document.Profiles.Add(game);Call("RefreshSavedGames",game.Id,dialogue.Id);
        Set("boundGameWindow",WindowCaptureSource.Describe(source.Handle));Set("boundGameId",game.Id);long start=Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;Set("boundGameStarted",start);
        ((TabControl)Get("toolPages")).SelectedTab=(TabPage)Get("gameTranslationPage");
        string WireKey(Bitmap image){var encoded=ImageTranslationService.EncodeForUpload(image,false);using var s=new MemoryStream(encoded.Bytes);using var im=new Bitmap(s);return Pixels(im);}
        string replyA="你的東西被人拿走了吧。這個給你，拿去用吧。",replyOld="拜託你了。";
        var replies=new Dictionary<string,string>{{WireKey(a),replyA},{WireKey(old),replyOld}};
        int requests=0,active=0,maxActive=0;TaskCompletionSource next=null;var holds=new List<TaskCompletionSource>();
        TaskCompletionSource Hold(){var h=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);holds.Add(h);return next=h;}
        using var http=new HttpClient(new Fake(async(request,token)=>{
            var json=JObject.Parse(await request.Content.ReadAsStringAsync(token));string url=json.Descendants().OfType<JValue>().Where(v=>v.Type==JTokenType.String).Select(v=>(string)v).Single(v=>v.StartsWith("data:image/"));
            using var stream=new MemoryStream(Convert.FromBase64String(url[(url.IndexOf(',')+1)..]));using var wire=new Bitmap(stream);string key=Pixels(wire);
            if(!replies.TryGetValue(key,out string text))throw new Exception("INVALID TEST unknown wire");requests++;maxActive=Math.Max(maxActive,++active);var gate=next;next=null;
            try{if(gate!=null)await gate.Task.WaitAsync(token);return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{message=new{content=text},finish_reason="stop"}}}),Encoding.UTF8,"application/json")};}finally{active--;}
        }));Set("imageTranslationService",new ImageTranslationService(openAiHttp:http));
        var capturePoint=new Point(185,592);
        object Work(Bitmap panel,string trigger,bool force=false,string region=null){var rect=new Rectangle(source.PointToScreen(capturePoint),panel.Size);var type=typeof(Form1).GetNestedType("ManualCaptureOrigin",BindingFlags.NonPublic);var origin=Activator.CreateInstance(type,new object[]{DateTimeOffset.Now,game.Id,game.Name,region??dialogue.Id,$"window:{source.Handle.ToInt64()}:{Environment.ProcessId}:{start}",rect});type.GetProperty("ClientRegion").SetValue(origin,new Rectangle(capturePoint,panel.Size));return Call("FreezeSavedWork",new Bitmap(panel),origin,trigger=="automatic_battle"?"戰鬥":"對話",trigger,force);}
        bool Enqueue(Bitmap panel,string trigger,bool force=false)=> (bool)Call("EnqueueSavedWork",Work(panel,trigger,force),trigger.StartsWith("automatic_"));
        void Observe(){var t=(Task)Call("ObserveRememberedAuto");Pump(()=>t.IsCompleted);if(t.IsFaulted)throw t.Exception;}
        Focus();source.Panel=a;source.Refresh();Enqueue(a,"controlled_seed_A");Pump(Idle);Check("seed_A_real_pipeline",requests==1&&Raw()==replyA);
        source.Panel=old;source.Refresh();Enqueue(old,"controlled_seed_old");Pump(Idle);Check("seed_old_real_pipeline",requests==2&&Raw()==replyOld);
        source.Panel=null;source.Refresh();var auto=(CheckBox)Get("rememberedAuto");auto.Checked=true;((System.Windows.Forms.Timer)Get("rememberedAutoTimer")).Stop();Pump(()=>(bool)Get("rememberedAutoBusy")==false);
        var planA=new Form1.RememberedPanelPlan(dialogue.Id,"對話01",roi,roi.Size,false,Array.Empty<Form1.RememberedPanelFrame>()){ContentType="對話"};
        var planB=new Form1.RememberedPanelPlan(battle.Id,"戰鬥01",roi,roi.Size,false,Array.Empty<Form1.RememberedPanelFrame>()){ContentType="戰鬥"};Set("rememberedPlans",new[]{planA,planB});
        source.Panel=blink;source.Refresh();int before=requests;Enqueue(a,"automatic_dialogue");Pump(()=>Raw()==replyA,2000);
        Check("user_F0_L1_blink_snapshot_is_visible",Raw()==replyA&&Reader()?.Visible==true&&requests==before,new{before,current=requests,comparison=compare.Reason});
        var battleRoi=new Rectangle(182,716,1090,190);
        var overlappingBattle=planB with{Bounds=battleRoi,ReferenceSize=battleRoi.Size};
        var foundDialogue=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{planA,overlappingBattle});
        var foundBattle=Form1.ChooseRememberedAutoPanel(frameBattle,new[]{planA,overlappingBattle},battle.Id);
        Check("overlap_fixture_has_valid_dialogue_candidate",foundDialogue?.Id==dialogue.Id);
        Check("same_physical_panel_uses_selected_battle_once",foundBattle?.Id==battle.Id,new{selected=foundBattle?.Id,dialogue=foundDialogue?.Id});
        source.Panel=old;source.Refresh();var held=Hold();before=requests;Enqueue(old,"automatic_dialogue",true);Pump(()=>requests==before+1);
        source.Panel=a;source.Refresh();Enqueue(a,"automatic_dialogue");Pump(()=>Raw()==replyA,1500);Check("cached_B_bypasses_held_A",Raw()==replyA&&active==1);
        held.SetResult();Pump(Idle);Check("late_A_does_not_replace_newer_presented_B",Raw()==replyA);
        var detected=Form1.ChooseRememberedAutoPanel(frameA,new[]{planA});
        if(detected==null)throw new Exception("INVALID TEST dialogue frame missing complete panel");
        using var admitted=frameA.Clone(detected.Value.Bounds,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        capturePoint=detected.Value.Bounds.Location;replies[WireKey(admitted)]=replyA;
        source.FullFrame=frameA;source.Refresh();Enqueue(admitted,"controlled_seed_framed");Pump(Idle);
        source.FullFrame=null;source.Panel=old;source.Refresh();held=Hold();before=requests;Enqueue(old,"controlled_manual_held",true);Pump(()=>requests==before+1);
        source.FullFrame=frameA;source.Refresh();((RememberedDialogueMonitor)Get("rememberedDialogue")).Reset();Observe();Pump(()=>false,400);Observe();
        Check("manual_reading_priority_kept",Raw()!=replyA||active==1);
        held.SetResult();Pump(Idle);before=requests;Pump(()=>false,30);Observe();Pump(()=>false,400);Observe();
        Check("unpresented_same_content_can_return_from_cache",Raw()==replyA&&requests==before,new{requests,before});
        ((ComboBox)Get("savedRegions")).SelectedItem=battle;Focus();source.FullFrame=null;source.Panel=a;source.Refresh();Enqueue(a,"automatic_dialogue");Pump(()=>Raw()==replyA,1500);
        Check("manual_target_different_auto_region_can_present",Raw()==replyA);
        var invalid=Work(a,"automatic_dialogue");Set("boundGameId","different");Check("different_source_cannot_present",!(bool)Call("SavedWorkCanPresent",invalid));((Bitmap)invalid.GetType().GetProperty("Image").GetValue(invalid)).Dispose();Set("boundGameId",game.Id);
        Check("API_stayed_serial",maxActive==1);
        auto.Checked=false;foreach(var h in holds)h.TrySetResult();
        File.WriteAllText(Path.Combine(args[1],"result.json"),JsonSerializer.Serialize(new{scope="Actual product cache/queue/presentation with original user panels and fake HTTP; not natural gameplay",sha,requests,maxActive,comparison=compare.Reason,checks,failed},new JsonSerializerOptions{WriteIndented=true}));
        Environment.Exit(failed==0?0:1);
    }
    static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
    static string Pixels(Bitmap image){using var s=new MemoryStream();using var writer=new BinaryWriter(s);writer.Write(image.Width);writer.Write(image.Height);for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)writer.Write(image.GetPixel(x,y).ToArgb());return Hash(s.ToArray());}
    class Source:Form{internal Bitmap Panel,FullFrame;protected override void OnPaint(PaintEventArgs e){e.Graphics.Clear(Color.Black);if(FullFrame!=null)e.Graphics.DrawImageUnscaled(FullFrame,0,0);else if(Panel!=null)e.Graphics.DrawImageUnscaled(Panel,185,592);}}
    sealed class Fake(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler{protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>send(r,t);}
}
