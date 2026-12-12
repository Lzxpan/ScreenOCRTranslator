// 2026-12-12 Steve Peng：正式版只計量；研發帳本仍限額。只對本機受控 HTTP 發送，憑證使用隔離測試值。
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using ScreenOCRTranslator;

internal static class ReleasePolicyChecks
{
    [STAThread] static int Main(string[] args)
    {
        string output=Path.GetFullPath(args[0]);Directory.CreateDirectory(output);
        var checks=new List<object>();
        void Check(string name,bool pass){checks.Add(new{name,pass});Console.WriteLine((pass?"PASS ":"FAIL ")+name);}
        Environment.SetEnvironmentVariable("SCREENOCR_DAILY_LEDGER",null);
        Environment.SetEnvironmentVariable("SCREENOCR_OFFSCREEN_UNTIL",null);
        string data=Path.Combine(output,"isolated-data");TestServiceSettings.Initialize(data);
        string day=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd");
        void Seed(string path,int count)=>File.WriteAllText(path,new JObject{[day]=new JObject{["external_confirmed"]=count,["attempts"]=new JArray()}}.ToString());
        var portProbe=new TcpListener(IPAddress.Loopback,0);portProbe.Start();int port=((IPEndPoint)portProbe.LocalEndpoint).Port;portProbe.Stop();
        using var listener=new HttpListener();listener.Prefixes.Add($"http://127.0.0.1:{port}/");listener.Start();
        int received=0;
        var server=Task.Run(async()=>{while(listener.IsListening){try{var c=await listener.GetContextAsync();Interlocked.Increment(ref received);c.Response.StatusCode=c.Request.RawUrl=="/failure"?500:200;c.Response.Close();}catch(HttpListenerException){break;}catch(ObjectDisposedException){break;}}});
        using var client=new HttpClient(new Stage2DailyBudget.HttpHandler()){Timeout=TimeSpan.FromSeconds(3)};
        string production=Path.Combine(data,"http-budget.json");Seed(production,300);
        try{using var r=client.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();Check("production_request_after_300_is_sent",r.StatusCode==HttpStatusCode.OK);}
        catch(Exception){Check("production_request_after_300_is_sent",false);}
        var snapshot=Stage2DailyBudget.ReadSnapshot();
        Check("production_usage_records_301",snapshot.Used==301);
        File.Delete(production);
        try{using var r=client.GetAsync($"http://127.0.0.1:{port}/failure").GetAwaiter().GetResult();Check("first_run_creates_usage_and_counts_failed_http",r.StatusCode==HttpStatusCode.InternalServerError&&Stage2DailyBudget.ReadSnapshot().Used==1);}
        catch(Exception){Check("first_run_creates_usage_and_counts_failed_http",false);}
        string research=Path.Combine(data,"research-budget.json");Seed(research,299);Environment.SetEnvironmentVariable("SCREENOCR_DAILY_LEDGER",research);
        using(var r=client.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult())Check("research_attempt_300_is_sent",r.StatusCode==HttpStatusCode.OK);
        try{using var r=client.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();Check("shared_ledger_also_allows_and_counts_301",r.StatusCode==HttpStatusCode.OK&&Stage2DailyBudget.ReadSnapshot().Used==301);}catch(Exception){Check("shared_ledger_also_allows_and_counts_301",false);}
        File.Delete(research);
        try{using var r=client.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();Check("missing_shared_ledger_initializes_usage",r.StatusCode==HttpStatusCode.OK&&Stage2DailyBudget.ReadSnapshot().Used==1);}catch(Exception){Check("missing_shared_ledger_initializes_usage",false);}
        File.WriteAllText(research,"invalid-json");int before=received;bool rejected=false;try{client.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();}catch(Newtonsoft.Json.JsonException){rejected=true;}
        Check("malformed_ledger_not_silently_overwritten",rejected&&received==before&&File.ReadAllText(research)=="invalid-json");
        Environment.SetEnvironmentVariable("SCREENOCR_DAILY_LEDGER",null);
        using(var canceled=new CancellationTokenSource()){canceled.Cancel();try{client.GetAsync($"http://127.0.0.1:{port}/",canceled.Token).GetAwaiter().GetResult();}catch(OperationCanceledException){}Check("canceled_before_send_does_not_count",Stage2DailyBudget.ReadSnapshot().Used==1&&received==before);}
        Check("no_embedded_key_defaults",ScreenOCRTranslator.Properties.Settings.Default.Properties.Cast<System.Configuration.SettingsProperty>().Where(p=>p.Name.StartsWith("ApiKey")).All(p=>string.IsNullOrEmpty(p.DefaultValue?.ToString())));
        var keys=new ApiKeyStore(Path.Combine(data,"empty-keys.dat"),data).Load(null,migrateMissing:false);
        Check("new_profile_key_store_empty",keys.Values.All(string.IsNullOrEmpty));
        const string sample="local-only-security-check-not-a-provider-key";
        string keyFile=Path.Combine(data,"roundtrip-keys.dat");var keyStore=new ApiKeyStore(keyFile,data);keys["ApiKey"]=sample;keyStore.Save(keys);
        Check("key_saved_encrypted_and_loads_only_from_local_store",!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(keyFile)).Contains(sample)&&keyStore.Load(null,migrateMissing:false)["ApiKey"]==sample);
        var logger=new DiagnosticLog(Path.Combine(output,"redaction"));DiagnosticLog.Current=logger;DiagnosticLog.RegisterSecrets(new[]{sample});
        logger.Record("security_check",new{detail=sample,api_key=sample});
        Check("diagnostic_log_redacts_registered_key",Directory.GetFiles(logger.DirectoryPath,"*.log").All(f=>!File.ReadAllText(f).Contains(sample)));
        ScreenOCRTranslator.Properties.Settings.Default.UpgradeRequired=false;
        Application.EnableVisualStyles();var form=new Form1(Path.Combine(output,"isolated-profile"));
        Check("title_has_only_product_and_version",System.Text.RegularExpressions.Regex.IsMatch(form.Text,@"^ScreenOCRTranslator V\d+\.\d+\.\d+$"));
        // 不顯示視窗：此項是產品控制項層級，不冒充最後 EXE 的 GUI 驗收。
        typeof(Form1).GetMethod("Form1_Load",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,new object[]{form,EventArgs.Empty});
        Check("loaded_title_has_only_product_and_version",System.Text.RegularExpressions.Regex.IsMatch(form.Text,@"^ScreenOCRTranslator V\d+\.\d+\.\d+$"));
        IEnumerable<Control> All(Control parent)=>parent.Controls.Cast<Control>().SelectMany(c=>new[]{c}.Concat(All(c)));
        Check("settings_page_has_no_date_or_http_counter",!All(form).OfType<Label>().Any(l=>l.Text.StartsWith("臺灣 ")&&l.Text.Contains("HTTP")));
        Check("existing_usage_button_is_preserved",All(form).OfType<Button>().Any(b=>b.Text=="模型／Token用量"));
        listener.Stop();server.GetAwaiter().GetResult();
        bool pass=checks.All(x=>(bool)x.GetType().GetProperty("pass").GetValue(x));
        File.WriteAllText(Path.Combine(output,"result.json"),JsonSerializer.Serialize(new{scope="Actual product HTTP handler, local listener, isolated settings and WinForms components; not final EXE GUI",dll_sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Form1).Assembly.Location))),checks,controlled_http=received,real_provider_http=0},new JsonSerializerOptions{WriteIndented=true}));
        Environment.Exit(pass?0:1);return 1;
    }
}
