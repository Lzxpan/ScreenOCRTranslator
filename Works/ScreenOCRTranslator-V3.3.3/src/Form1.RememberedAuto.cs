using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private readonly CheckBox rememberedAuto = new() { Text = "自動翻譯對話／戰鬥", AutoSize = true,
            AccessibleName = "已記憶對話與戰鬥區域，穩定新內容經快取或API；可隨時手動切區", Margin = new Padding(10,7,0,0) };
        private readonly System.Windows.Forms.Timer rememberedAutoTimer = new() { Interval = 500 };
        private readonly RememberedDialogueMonitor rememberedDialogue = new();
        private string rememberedRequestContext;
        private long rememberedRequestEpoch;
        private bool rememberedAutoBusy;
        private long rememberedAutoEpoch;
        private string rememberedManualRegionId;
        // 2026-12-08 Steve Peng：人工選區只更新觀察版本與優先範圍，不關自動意圖、不取消在途工作。
        private void PreferRememberedRegion()
        {
            // 2026-12-09 Steve Peng：人工目標與對話監看分開；切區只撤舊呈現資格，不重設已確認對話。
            savedSelectionEpoch++;rememberedManualRegionId=SavedRegion?.Id;
            if(rememberedAuto.Checked)SetRememberedState("人工目標已切換；對話自動持續監看");
        }
        private string rememberedPendingId, rememberedConfirmedId, rememberedState;
        private int rememberedHits;
        private Rectangle rememberedPendingBounds, rememberedConfirmedBounds, rememberedValidatedCrop;
        private string rememberedValidatedCaptureId;
        private RememberedPanelPlan[] rememberedPlans;
        internal sealed record RememberedPanelFrame(TranslationRegion Region, Rectangle Bounds);
        internal sealed record RememberedPanelPlan(string Id, string Name, Rectangle Bounds, Size ReferenceSize,
            bool RequireSize, RememberedPanelFrame[] Frames)
        { public string ContentType { get; init; } }

        // 2026-12-06 Steve Peng：依玩家保存的既有類型，對話優先、物品／魔法其次、選單再後。
        // 商店、技能與說明目前共用「物品／魔法」分類；不由區域名稱猜語意，不改舊資料格式。
        private static int RememberedPriority(RememberedPanelPlan plan) => plan.ContentType switch
            { "對話"=>0,"物品／魔法"=>1,"選單"=>2,_=>3 };

        // 2026-12-06 Steve Peng：沿用既有完整外框及四角定位。只決定擷取候選，不判同文、不取得畫權或派送。
        // 額外框、缺框、非唯一歸屬都拒絕；容許漏判，玩家可切回原手動／控制器流程。
        internal static RememberedPanelFrame[] CompleteRememberedFrames(Bitmap image)
        {
            var scope = new Rectangle(Point.Empty,image.Size);
            return SceneRegionDetector.Detect(image,geometryOnly:true)
                .Select(r=>new RememberedPanelFrame(r,ProfileGeometry.ToScreen(r.Bounds,scope)))
                .Where(c=>c.Region.BorderTemplate?.Length==18432 && RegionBorderDetector.TryGetTemplateCornerBounds(c.Region,out var corners) &&
                    corners.Width>0 && corners.Height>0 && new Rectangle(0,0,96,64).Contains(corners) &&
                    c.Bounds.Width>0 && c.Bounds.Height>0 && scope.Contains(c.Bounds)).ToArray();
        }
        internal static bool MatchesRememberedPanel(Bitmap crop, RememberedPanelPlan plan)
        {
            if(crop.Size!=plan.ReferenceSize || plan.Frames.Length==0)return false;
            var current=CompleteRememberedFrames(crop);
            if(current.Length!=plan.Frames.Length)return false;
            var owners=new HashSet<int>();
            foreach(var reference in plan.Frames)
            {
                if(!RegionBorderDetector.TryLocateAnywhere(crop,reference.Region,current.Select(c=>c.Region).ToArray(),
                    out var frame,out _,out _,expectedSourceSize:plan.RequireSize?reference.Bounds.Size:null))return false;
                var matches=current.Select((c,i)=>(c,i)).Where(x=>frame.Width>0 && frame.Height>0 && x.c.Bounds.Contains(frame)).ToArray();
                if(matches.Length!=1 || !owners.Add(matches[0].i))return false;
            }
            return owners.Count==current.Length;
        }
        internal static string ChooseRememberedPanel(Bitmap client, IReadOnlyList<RememberedPanelPlan> plans)
        {
            // ponytail: 最多沿用現有32個區域逐一核對；超過1秒就漏判回手動，不另建排程或近似排名。
            var watch=Stopwatch.StartNew(); var scope=new Rectangle(Point.Empty,client.Size);
            var found=new List<RememberedPanelPlan>();
            if(plans.Select(p=>p.Id).Distinct().Count()!=plans.Count)return null;
            foreach(var plan in plans)
            {
                if(watch.ElapsedMilliseconds>1000 || plan.Bounds.Width<=0 || plan.Bounds.Height<=0 || !scope.Contains(plan.Bounds))return null;
                using var crop=client.Clone(plan.Bounds,PixelFormat.Format24bppRgb);
                if(!MatchesRememberedPanel(crop,plan))continue;
                found.Add(plan);
            }
            if(watch.ElapsedMilliseconds>1000 || found.Count==0)return null;
            var best=found.Where(p=>RememberedPriority(p)==found.Min(RememberedPriority)).ToArray();
            return best.Length==1?best[0].Id:null;
        }
        // 2026-12-07 Steve Peng：原流程要求參考圖整套框重現，且所有用途一起比對。
        // 玩家已指定對話搜尋範圍；只沿用既有當幀抓框與四角資格，不比對舊文字或調整分數。
        // 僅接受唯一且四邊未碰選區裁切邊界的框；多框／缺邊／無框回傳未知。Bitmap由呼叫者持有。
        internal static Rectangle? FindSingleDialoguePanel(Bitmap crop)
        {
            var complete=CompleteRememberedFrames(crop).Select(f=>f.Bounds)
                .Where(b=>b.Left>0 && b.Top>0 && b.Right<crop.Width && b.Bottom<crop.Height).ToArray();
            if(complete.Length!=0)return complete.Length==1?complete[0]:null;
            // 2026-12-07 Steve Peng：彩色裝飾框已有舊偵測器完整四邊、外側框色及文字結構證據，
            // 卻被專用L角模板再次排除。僅對玩家對話ROI使用原完整面板候選，不放寬舊偵測器或原位資格。
            // 缺邊、無字、多框、碰到選區裁切邊界仍拒絕；使用其完整Bounds送原始彩圖。
            var framed=SceneRegionDetector.Detect(crop,geometryOnly:false)
                .Where(r=>r.BorderTemplate?.Length==18432)
                .Select(r=>ProfileGeometry.ToScreen(r.Bounds,new Rectangle(Point.Empty,crop.Size)))
                .Where(b=>b.Left>0 && b.Top>0 && b.Right<crop.Width && b.Bottom<crop.Height).ToArray();
            return framed.Length==1?framed[0]:null;
        }
        internal static (string Id,Rectangle Bounds)? ChooseDialoguePanel(Bitmap client,IReadOnlyList<RememberedPanelPlan> plans)
        {
            var scope=new Rectangle(Point.Empty,client.Size);
            // 2026-12-07 Steve Peng：原先把同一面板落入兩個保存範圍當成多面板，造成全部拒絕。
            // 先在對話搜尋聯集找唯一當幀框，再依保存順序核對完整涵蓋它的區域；不比相似度。
            // 多個實際框或缺邊仍回未知，最後回到所選ROI重驗，維持玩家擷取與提示框座標一致。
            var eligible=plans.Where(p=>p.ContentType=="對話" && p.Bounds.Width>0 && p.Bounds.Height>0 && scope.Contains(p.Bounds)).ToArray();
            if(eligible.Length==0)return null;
            var search=eligible.Select(p=>p.Bounds).Aggregate(Rectangle.Union);
            using var shared=client.Clone(search,PixelFormat.Format24bppRgb);
            var found=FindSingleDialoguePanel(shared);
            if(found==null)return null;
            var actual=found.Value;actual.Offset(search.Location);
            foreach(var plan in eligible)
            {
                if(actual.Left<=plan.Bounds.Left || actual.Top<=plan.Bounds.Top || actual.Right>=plan.Bounds.Right || actual.Bottom>=plan.Bounds.Bottom)continue;
                if(plan.Bounds==search)return (plan.Id,actual);
                using var crop=client.Clone(plan.Bounds,PixelFormat.Format24bppRgb);
                var panel=FindSingleDialoguePanel(crop);
                if(panel==null)continue;
                var bounds=panel.Value;bounds.Offset(plan.Bounds.Location);return (plan.Id,bounds);
            }
            return null;
        }
        // 2026-12-08 Steve Peng：只擴充玩家已標戰鬥的範圍；不發現未知戰鬥或另建排程。
        // 對話仍優先；多個戰鬥ROI不猜選，空白／不穩定由原監看拒絕，允許漏掉快速訊息。
        internal static (string Id,Rectangle Bounds)? ChooseRememberedAutoPanel(Bitmap client,IReadOnlyList<RememberedPanelPlan> plans,string selectedBattleId=null,
            int geometryTolerancePx=RememberedDialogueMonitor.MaxGeometryTolerancePx)
        {
            bool SamePanel(Rectangle a,Rectangle b)=>Math.Abs(a.Left-b.Left)<=geometryTolerancePx && Math.Abs(a.Top-b.Top)<=geometryTolerancePx &&
                Math.Abs(a.Right-b.Right)<=geometryTolerancePx && Math.Abs(a.Bottom-b.Bottom)<=geometryTolerancePx;
            // 2026-12-09 Steve Peng：舊版對話漏判會回退戰鬥地板；現在只有明確選戰鬥才走戰鬥ROI。
            var dialogue=ChooseDialoguePanel(client,plans);
            if(selectedBattleId==null)return dialogue;
            var scope=new Rectangle(Point.Empty,client.Size);
            var battle=plans.Where(p=>p.ContentType=="戰鬥" && (selectedBattleId==null || p.Id==selectedBattleId) &&
                p.Bounds.Width>0 && p.Bounds.Height>0 && scope.Contains(p.Bounds)).ToArray();
            if(battle.Length!=1)return dialogue;
            using var crop=client.Clone(battle[0].Bounds,PixelFormat.Format24bppRgb);
            // 2026-12-10 Steve Peng：原先只憑文字前景接受整個戰鬥ROI，會送出跨框選單及狀態。
            // 重用同一影格的唯一完整面板；裁切邊界、多框或無框均回手動，不另做戰鬥語意分類。
            var panel=FindSingleDialoguePanel(crop);
            // 同幀較大對話ROI已取得完整框時，可彌補人工戰鬥ROI四邊的既有幾何微差；送出的仍是完整框。
            if(panel==null)return dialogue is {} complete && SamePanel(complete.Bounds,battle[0].Bounds)?(battle[0].Id,complete.Bounds):dialogue;
            var bounds=panel.Value;bounds.Offset(battle[0].Bounds.Location);
            // 2026-12-10 Steve Peng：同一實體框落入對話與所選戰鬥ROI時，舊對話優先使戰鬥永遠飢餓。
            // 只以同幀完整框四邊的現役幾何容差認同一實體，採人工指定戰鬥屬性；不同框仍保留對話優先。
            if(dialogue is {} other && !SamePanel(other.Bounds,bounds))return dialogue;
            return (battle[0].Id,bounds);
        }
        private RememberedPanelPlan[] LoadDialogueSearchPlans(GameProfile game,Size client,uint dpi)
        {
            var scope=new Rectangle(Point.Empty,client);var viewport=ProfileGeometry.ToScreen(game.Viewport,scope);
            var plans=new List<RememberedPanelPlan>();
            foreach(var region in game.Regions.Where(r=>r.Enabled && r.ManualClientWidth>0 && r.ManualContentType is "對話" or "戰鬥"))
            {
                var bounds=ProfileGeometry.ToScreen(region.Bounds,viewport);
                if(region.ManualClientWidth!=client.Width || region.ManualClientHeight!=client.Height || region.ManualDpi!=dpi ||
                    bounds.Size!=new Size(region.ManualSelectionWidth,region.ManualSelectionHeight) || !scope.Contains(bounds))
                {DiagnosticLog.Write("region.auto_region_rejected",new{game_id=game.Id,region_id=region.Id,reason="source_geometry",sent_to_llm=false});continue;}
                plans.Add(new RememberedPanelPlan(region.Id,region.Name,bounds,bounds.Size,false,Array.Empty<RememberedPanelFrame>()){ContentType=region.ManualContentType});
            }
            return plans.ToArray();
        }
        private RememberedPanelPlan[] LoadRememberedPlans(GameProfile game, Size client, uint dpi, string root)
        {
            var viewport=ProfileGeometry.ToScreen(game.Viewport,new Rectangle(Point.Empty,client));
            var plans=new List<RememberedPanelPlan>();
            foreach(var region in game.Regions.Where(r=>r.Enabled && r.ManualClientWidth>0))
            {
                var bounds=ProfileGeometry.ToScreen(region.Bounds,viewport);
                if(region.ManualClientWidth!=client.Width || region.ManualClientHeight!=client.Height || region.ManualDpi!=dpi ||
                    bounds.Size!=new Size(region.ManualSelectionWidth,region.ManualSelectionHeight) || !new Rectangle(Point.Empty,client).Contains(bounds))
                    throw new InvalidOperationException("區域尺寸或DPI不符，請先重新框選或使用手動。");
                string file=Path.Combine(root,"region-previews",game.Id,region.Id+".png");
                if(!File.Exists(file) || new FileInfo(file).Length>8*1024*1024)throw new InvalidOperationException("參考圖缺少或過大，請先使用手動。");
                using var image=new Bitmap(file);
                if(image.Size!=bounds.Size || (long)image.Width*image.Height>16_000_000)throw new InvalidOperationException("參考圖尺寸不符，請重新框選。");
                var frames=CompleteRememberedFrames(image);
                if(frames.Length==0)throw new InvalidOperationException("部分區域沒有完整外框，請先使用手動。");
                plans.Add(new RememberedPanelPlan(region.Id,region.Name,bounds,image.Size,game.ClientAspectRatio>0,frames)
                    { ContentType=region.ManualContentType });
            }
            return plans.ToArray();
        }
        private void InitializeRememberedAuto()
        {
            toolTips.SetToolTip(rememberedAuto,"監看已保存對話及戰鬥；可隨時人工切區，支援類型繼續監看，其他類型等待人工翻譯。");
            rememberedAuto.CheckedChanged+=(_,_)=>
            {
                rememberedAutoEpoch++;rememberedManualRegionId=null; rememberedPlans=null; rememberedPendingId=rememberedConfirmedId=null; rememberedHits=0;
                rememberedDialogue.Reset();
                rememberedUnpresentedContext=null;
                rememberedPendingBounds=rememberedConfirmedBounds=Rectangle.Empty;rememberedValidatedCaptureId=null;
                if(rememberedAuto.Checked){rememberedAutoTimer.Start();SetRememberedState("自動翻譯：等待有效面板及穩定文字");_ = ObserveRememberedAuto();}
                else{rememberedAutoTimer.Stop();savedAutomaticWork?.Image.Dispose();savedAutomaticWork=null;HideSelectedRegionHint("automatic_selection_off");SetRememberedState("手動選區；可用控制器切區及翻譯");}
            };
            rememberedAutoTimer.Tick+=async(_,_)=>await ObserveRememberedAuto();
            // 2026-12-06 Steve Peng：啟用時沿用原開始翻譯的前景核對；只切回一次，背景觀察不搶焦點。
            rememberedAuto.Click+=(_,_)=>
            {
                if(!rememberedAuto.Checked)return;
                try
                {
                    if(!SavedInteractionAllowed || profileStoreLocked)throw new InvalidOperationException("請先完成目前框選。");
                    var source=CheckSavedWindow(out var expected);
                    if(!SavedGame.Regions.Any(r=>r.Enabled && r.ManualClientWidth>0))throw new InvalidOperationException("請先保存並啟用翻譯區域。");
                    ProfileSetForegroundWindow(source.Handle);
                    if(!WaitForProfileWindowReady(source.Handle) || !source.TryGetClientBounds(out var current) || current!=expected)
                        throw new InvalidOperationException("無法切回原遊戲；請確認視窗有效後重新啟用。");
                    DiagnosticLog.Write("region.auto_start_focus",new{game_id=SavedGame.Id,window=source.Handle.ToInt64(),focused=true,sent_to_llm=false});
                }
                catch(Exception ex) when(ex is InvalidOperationException || ex is ArgumentException || ex is System.ComponentModel.Win32Exception)
                {rememberedAuto.Checked=false;SetRememberedState("自動選區未啟用："+ex.Message);}
            };
            toolPages.SelectedIndexChanged+=(_,_)=>{if(toolPages.SelectedTab!=gameTranslationPage)PauseRememberedAuto("已切換工具頁，自動選區暫停");};
            Disposed+=(_,_)=>{rememberedAutoEpoch++;rememberedAutoTimer.Dispose();};
        }
        private void PauseRememberedAuto(string reason)
        {
            rememberedDialogue.Reset();
            rememberedAutoEpoch++; rememberedPlans=null; rememberedConfirmedId=rememberedPendingId=null; rememberedHits=0;
            rememberedPendingBounds=rememberedConfirmedBounds=Rectangle.Empty;rememberedValidatedCaptureId=null;
            if(!rememberedAuto.Checked)return;
            rememberedAuto.Checked=false; SetRememberedState(reason+"；重新勾選可恢復");
        }
        private void SetRememberedState(string text)
        {
            if(IsDisposed || rememberedState==text)return;
            rememberedState=text; SafeStatus(text);
            DiagnosticLog.Write("region.auto_state",new{game_id=SavedGame?.Id,region_id=rememberedConfirmedId,state=text,sent_to_llm=false});
        }
        private void RememberedUnknown(string reason)
        {
            // 短暫漏框只撤候選，不丟最後已派送的內容證據；重新出現仍須同來源正文核對。
            rememberedDialogue.Unconfirmed();
            rememberedPendingId=rememberedConfirmedId=null; rememberedHits=0; HideSelectedRegionHint("automatic_unknown");
            rememberedPendingBounds=rememberedConfirmedBounds=Rectangle.Empty;rememberedValidatedCaptureId=null;
            SetRememberedState(reason+"；可直接切區或人工翻譯");
            gameTranslationInfo.Text=gameTranslationOrigin!=null?"自動區域未確認｜"+gameTranslationInfoRaw:
                "自動區域未確認；請手動選擇完整範圍，再按翻譯。";
            translationReader?.SetRegionContext("自動選區未確認｜下方仍為上次快照");
            translationReader?.ShowManualRefreshFailure("自動選區未確認，保留原來源快照");
        }
        private bool RememberedContextAllowed() => ControllerForegroundSnapshot.Read(boundGameWindow,
            IsHandleCreated?Handle:IntPtr.Zero,
            translationReader is {IsHandleCreated:true,IsDisposed:false}?translationReader.Handle:IntPtr.Zero).Allowed;
        // 2026-12-07 Steve Peng：正文語境與影像快取分開；幾何須另經完整列對齊，不改原始快取key。
        private string RememberedContentContext(ManualCaptureOrigin origin,Bitmap image,string gameId)
        {
            return PanelContentContext(PanelRequestContext(origin,image,BuildLlmCredentials(),PanelRequestPrompt(gameId)));
        }

        private async Task ObserveRememberedAuto()
        {
            if(!rememberedAuto.Checked || rememberedAutoBusy || !SavedInteractionAllowed || profileStoreLocked || IsDisposed)return;
            if(toolPages.SelectedTab!=gameTranslationPage)return;
            rememberedAutoBusy=true; long epoch=rememberedAutoEpoch;
            try
            {
                var source=CheckSavedWindow(out var client);
                if(!RememberedContextAllowed()){RememberedUnknown("等待已綁定遊戲或本助手前景");return;}
                var game=ProfileStore.Copy(profileDocument).Profiles.Single(p=>p.Id==SavedGame.Id);
                uint dpi=WindowCaptureSource.GetDpiForWindow(source.Handle);
                var cache=rememberedPlans;
                var watch=Stopwatch.StartNew();
                var capturedAt=DateTimeOffset.Now;
                var image=CaptureGameWindow(source,client);
                string selectedBattleId=SavedRegion?.ManualContentType=="戰鬥"?SavedRegion.Id:null;
                var result=await Task.Run(()=>{using(image){var plans=cache??LoadDialogueSearchPlans(game,client.Size,dpi);
                    var selection=ChooseRememberedAutoPanel(image,plans,selectedBattleId,game.GeometryTolerancePx);
                    return (plans,selection,crop:selection is {} found?image.Clone(found.Bounds,PixelFormat.Format24bppRgb):null);}});
                using var panelImage=result.crop;
                // 2026-12-07 Steve Peng：玩家擷取已接管來源；晚完成的背景觀察不可再改選區。
                if(IsDisposed || epoch!=rememberedAutoEpoch || !rememberedAuto.Checked || !SavedInteractionAllowed)return;
                var currentSource=CheckSavedWindow(out var current);
                if(SavedGame?.Id!=game.Id || currentSource.Handle!=source.Handle || current!=client || !RememberedContextAllowed() ||
                    WindowCaptureSource.GetDpiForWindow(source.Handle)!=dpi){RememberedUnknown("來源已改變");return;}
                rememberedPlans=result.plans;
                if(result.selection==null){RememberedUnknown("已記憶範圍未確認完整文字或唯一面板");return;}
                string id=result.selection.Value.Id;var panel=result.selection.Value.Bounds;
                if(rememberedPendingId==id && rememberedPendingBounds==panel)rememberedHits++;
                else{rememberedPendingId=id;rememberedPendingBounds=panel;rememberedHits=1;}
                bool changed=rememberedConfirmedId!=id || rememberedConfirmedBounds!=panel;
                rememberedConfirmedId=id;rememberedConfirmedBounds=panel;
                if(changed)
                {
                    DiagnosticLog.Write("region.auto_selected",new{game_id=game.Id,region_id=id,analysis_ms=watch.Elapsed.TotalMilliseconds,
                        search_bounds=rememberedPlans.Single(p=>p.Id==id).Bounds,bounds=panel,method="current_panel_in_dialogue_roi",confirmations=rememberedHits,sent_to_llm=false});
                }
                var actual=new Rectangle(client.X+panel.X,client.Y+panel.Y,panel.Width,panel.Height);
                var actualRegion=game.Regions.Single(r=>r.Id==id);
                var origin=new ManualCaptureOrigin(capturedAt,game.Id,game.Name,id,
                    $"window:{source.Handle.ToInt64()}:{source.ProcessId}:{boundGameStarted}",actual){ClientRegion=panel};
                string context=RememberedContentContext(origin,panelImage,game.Id);
                rememberedDialogue.GeometryTolerancePx=game.GeometryTolerancePx;
                rememberedDialogue.CaptureOrigin=panel.Location;
                string decision=rememberedDialogue.Observe(panelImage,context,capturedAt,game.StableMs);
                if(decision!="same")DiagnosticLog.Write("region.auto_content",new{game_id=game.Id,region_id=id,decision,
                    difference=double.IsNaN(rememberedDialogue.LastDifference)?(double?)null:rememberedDialogue.LastDifference,limit=RememberedDialogueMonitor.DifferenceLimit,
                    comparison_reason=rememberedDialogue.LastComparisonReason,
                    geometry_tolerance_px=game.GeometryTolerancePx,
                    method="existing_gray_ink_rows_crosscheck",analysis_ms=watch.Elapsed.TotalMilliseconds,captured_at=capturedAt,bounds=panel,sent_to_llm=false});
                bool cacheRePresent=decision=="same" && rememberedUnpresentedContext==context &&
                    !ManualSavedWorkPending && capturedAt>manualReadingAfter;
                if(decision=="same" && !cacheRePresent) {SetRememberedState("自動翻譯：內容未變，不重送");return;}
                if(cacheRePresent){decision="send";rememberedUnpresentedContext=null;DiagnosticLog.Write("region.auto_cache_represent",new{game_id=game.Id,region_id=id,sent_to_llm=false});}
                UpdateSavedRegionContext(decision=="no_text"?"等待文字｜上次快照":"新內容確認中｜上次快照");
                translationReader?.ShowManualRefreshFailure(decision=="no_text"?"面板內尚無可確認文字":"新對話確認中；下方仍為上次快照");
                if(decision!="send") {SetRememberedState(decision=="no_text"?"自動翻譯：等待文字":"自動翻譯：等待正文穩定");return;}
                rememberedRequestContext=context;rememberedRequestEpoch=epoch;
                string trigger=actualRegion.ManualContentType=="戰鬥"?"automatic_battle":"automatic_dialogue";
                DiagnosticLog.Write("region.auto_dispatch",new{game_id=game.Id,region_id=id,capture_id=origin.CaptureId,
                    captured_at=capturedAt,region=actual,trigger});
                SetRememberedState("自動翻譯：取得翻譯中");
                EnqueueSavedWork(FreezeSavedWork(new Bitmap(panelImage),origin,actualRegion.ManualContentType??"一般",trigger,false) with{CacheOnly=cacheRePresent},true);
            }
            catch(OutOfMemoryException){if(!IsDisposed && epoch==rememberedAutoEpoch)PauseRememberedAuto("參考圖無法安全載入，請使用手動");}
            catch(Exception ex) when(ex is InvalidOperationException || ex is IOException || ex is ArgumentException || ex is System.ComponentModel.Win32Exception || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.ExternalException)
            {if(!IsDisposed && epoch==rememberedAutoEpoch)RememberedUnknown("自動選區未確認："+ex.Message);}
            finally{rememberedAutoBusy=false;}
        }

        // 功能：核對合法晚回覆是否仍屬當前對話；失配只保留原歷史，不取得任何原位畫權。
        // 每次重取同一綁定遊戲的當前影格，來源／DPI／尺寸／面板不符時保守拒絕呈現。
        private async Task<bool> RememberedReplyStillCurrent(ManualCaptureOrigin origin,SavedPanelWork snapshot=null)
        {
            snapshot??=activeSavedWork;
            long epoch=snapshot?.AutoEpoch??rememberedRequestEpoch;
            if(!rememberedAuto.Checked || epoch!=rememberedAutoEpoch || SavedGame?.Id!=origin.GameId ||
                !SavedGame.Regions.Any(r=>r.Id==origin.RegionId && r.Enabled))return false;
            try
            {
                var source=CheckSavedWindow(out var client);
                if(!RememberedContextAllowed() || origin.SourceId!=$"window:{source.Handle.ToInt64()}:{source.ProcessId}:{boundGameStarted}")return false;
                using var frame=CaptureGameWindow(source,client);
                var selection=ChooseRememberedAutoPanel(frame,rememberedPlans??Array.Empty<RememberedPanelPlan>(),
                    SavedRegion?.ManualContentType=="戰鬥"?SavedRegion.Id:null);
                if(selection is not {} selected || selected.Id!=origin.RegionId)return false;
                using var crop=frame.Clone(selected.Bounds,PixelFormat.Format24bppRgb);
                string context=RememberedContentContext(origin,crop,origin.GameId);
                rememberedDialogue.GeometryTolerancePx=SavedGame.GeometryTolerancePx;
                rememberedDialogue.CaptureOrigin=selected.Bounds.Location;
                // 影像與來源屬本次呼叫；讓來源改變後的回覆只進歷史，之後監看會處理新頁。
                if(snapshot is {} work)
                {
                    string originalContext=PanelContentContext(PanelRequestContext(work.Origin,work.Image,work.Credentials,work.Prompt));
                    var before=RememberedDialogueMonitor.ReadAt(work.Image,work.Origin.ClientRegion.Location);
                    var now=RememberedDialogueMonitor.ReadAt(crop,selected.Bounds.Location);
                    return context==originalContext && RememberedDialogueMonitor.CompareBody(before,now,work.GeometryTolerancePx).Content==MonitoredRowEvidence.Content.Same;
                }
                return await Task.FromResult(rememberedDialogue.Matches(crop,context));
            }
            catch(Exception ex) when(ex is InvalidOperationException || ex is ArgumentException || ex is System.ComponentModel.Win32Exception)
            {return false;}
        }
        // 功能：只對自動接管的本次實際裁圖再核對；失配停在API前。一般手動與舊圖重試沿用原契約。
        private async Task<bool> ValidateRememberedAutoCapture(Bitmap image, ManualCaptureOrigin origin)
        {
            if(!rememberedAuto.Checked || !namedRegionActive)return true;
            var plan=rememberedPlans?.SingleOrDefault(p=>p.Id==SavedRegion?.Id);
            // 玩家送譯以本次影像重新驗框，不因背景分析busy而拒絕；來源、epoch及完整框檢查仍保留。
            if(plan==null || rememberedConfirmedId!=plan.Id){SetRememberedState("自動區域未確認，請稍後或切回手動");return false;}
            long epoch=rememberedAutoEpoch; rememberedAutoBusy=true;
            try
            {
                rememberedValidatedCaptureId=null;
                var panel=await Task.Run<Rectangle?>(()=>image.Size!=plan.Bounds.Size?null:FindSingleDialoguePanel(image));
                if(IsDisposed || !rememberedAuto.Checked || epoch!=rememberedAutoEpoch)return false;
                var (source,client,area)=ResolveSavedRegion();
                bool same=origin.GameId==SavedGame.Id && origin.RegionId==SavedRegion.Id && origin.Region==lastCapturedRegion &&
                    origin.SourceId==$"window:{source.Handle.ToInt64()}:{source.ProcessId}:{boundGameStarted}" &&
                    new Rectangle(area.X-client.X,area.Y-client.Y,area.Width,area.Height)==plan.Bounds;
                if(panel==null || !same || !RememberedContextAllowed()){RememberedUnknown("本次實際影像未通過完整區域核對，未送譯");return false;}
                rememberedValidatedCrop=panel.Value;rememberedValidatedCaptureId=origin.CaptureId;
                var actual=new Rectangle(origin.Region.X+panel.Value.X,origin.Region.Y+panel.Value.Y,panel.Value.Width,panel.Value.Height);
                DiagnosticLog.Write("region.auto_capture_verified",new{origin.GameId,origin.RegionId,origin.CaptureId,origin.CapturedAt,source_roi=origin.Region,region=actual,panel_crop=panel.Value,same_wire_image=true});
                return true;
            }
            finally{rememberedAutoBusy=false;}
        }
    }
}
