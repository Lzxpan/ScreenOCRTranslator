using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    // 2026-12-05 Steve Peng：只重用同遊戲／來源／區域／設定與完全相同完整面板。
    // 精確影像身分可阻擋靜態重送，不用於判定自然波動下文字是否相同。
    internal sealed class PanelTranslationCache
    {
        private readonly Dictionary<string, (DateTimeOffset At, string Text, string Provider, string Model,
            string SourceKey, string RequestId)> rows = new();
        private (string Context, string Key, byte[] Png)? previousPanel;
        private sealed record Anchor(string Context, string Key, byte[] Png, MonitoredRowEvidence.Source Body,
            string RequestId);
        // ponytail: 最多8個近期完整面板、分析陣列加PNG合計16MiB；超量只降低命中率，不增加無界搜尋。
        private readonly List<Anchor> anchors = new();
        private readonly Dictionary<string, (string Context, string SourceKey, Rectangle Geometry, GeminiResult Result)> templates = new();
        private const int MaxAnchors = 8;
        private const long MaxEvidenceBytes = 16 * 1024 * 1024;
        internal GeminiResult Get(string key)
        {
            if (!rows.TryGetValue(key, out var row) || DateTimeOffset.UtcNow - row.At > TimeSpan.FromMinutes(20)) return null;
            if(row.SourceKey!=key && (!rows.TryGetValue(row.SourceKey,out var source) || source.SourceKey!=row.SourceKey ||
                DateTimeOffset.UtcNow-source.At>TimeSpan.FromMinutes(20)))return null;
            return new GeminiResult { Text = row.Text, ProviderName = row.Provider, ModelName = row.Model,
                HttpStatus = 200, ReusedEffectiveRequest = true, PanelCacheLayer = "L1", PanelCacheSourceKey = row.SourceKey,
                PanelCacheSourceRequestId=row.RequestId,PanelCacheOriginalText = row.Text };
        }
        internal void Put(string key, GeminiResult result)
        {
            if (result == null || result.PanelCacheLayer == "L3" || result.HttpStatus != 200 || !string.IsNullOrWhiteSpace(result.Error) || string.IsNullOrWhiteSpace(result.Text)) return;
            string sourceKey=result.PanelCacheSourceKey??key;
            if(sourceKey!=key && Get(sourceKey)==null)return;
            InvalidateDerived(key);
            if (rows.Count >= 64 && !rows.ContainsKey(key))
            {var oldest=rows.Where(pair=>pair.Key!=sourceKey).OrderBy(pair=>pair.Value.At).First().Key;InvalidateDerived(oldest);rows.Remove(oldest);}
            rows[key] = (DateTimeOffset.UtcNow,result.Text,result.ProviderName,result.ModelName,sourceKey,result.PanelCacheSourceRequestId);
        }

        // 來源raw更新／淘汰時，L2晉升的精確別名與L3模板一併失效，其他API原文不刪。
        private void InvalidateDerived(string sourceKey)
        {
            foreach(var alias in rows.Where(pair=>pair.Key!=sourceKey&&pair.Value.SourceKey==sourceKey).Select(pair=>pair.Key).ToArray())rows.Remove(alias);
            foreach(var template in templates.Where(pair=>pair.Value.SourceKey==sourceKey).Select(pair=>pair.Key).ToArray())templates.Remove(template);
        }

        // 2026-12-07 Steve Peng：完整PNG不同原先直接重送。只保留最後一次成功來源的有界影像，
        // 沿既有前景與箭頭輪廓核對顏色動畫；不學習或寫入玩家圖元、不授予回貼畫權。
        // 原圖與結果不變，Bitmap僅在本次比對存活；跨遊戲／區域／來源／翻譯設定仍拒用。
        internal void Put(string key, GeminiResult result, string context, Bitmap image, string contentContext = null,
            string requestId = null, Rectangle? capturedClientRegion = null)
        {
            Put(key,result);
            if(Get(key)==null || (long)image.Width*image.Height>2_000_000)return;
            using var bytes=new MemoryStream();image.Save(bytes,ImageFormat.Png);
            if(bytes.Length>8*1024*1024)return;
            byte[] png=bytes.ToArray();previousPanel=(context,key,png);
            if(capturedClientRegion is not {} clientRegion || clientRegion.Size!=image.Size)return;
            var body=RememberedDialogueMonitor.ReadAt(image,clientRegion.Location);
            if(body==null)return;
            anchors.RemoveAll(a=>a.Key==key || Get(a.Key)==null);
            anchors.Add(new Anchor(contentContext??context,key,png,body,requestId));
            long Cost(Anchor a)=>a.Png.LongLength+a.Body.Gray.LongLength+a.Body.Ink.LongLength+a.Body.Excluded.LongLength;
            while(anchors.Count>MaxAnchors || anchors.Sum(Cost)>MaxEvidenceBytes)anchors.RemoveAt(0);
        }

        // 功能：精確key未命中後，只重用同來源語境且完整筆畫可對齊的譯文；數字仍屬正文。
        // 輸入完整當幀原圖及集中幾何容差；輸出L2或null，圖片與精確key不改，不取得原位畫權。
        internal GeminiResult GetContentVariant(string context, Bitmap current, int geometryTolerancePx,
            Rectangle capturedClientRegion, out string reason)
        {
            reason="no_matching_source_anchor";
            if(capturedClientRegion.IsEmpty || capturedClientRegion.Size!=current.Size){reason="captured_client_geometry_unavailable";return null;}
            var candidates=anchors.Where(a=>a.Context==context && Get(a.Key)!=null).Reverse().Take(MaxAnchors).ToArray();
            if(candidates.Length==0)return null;
            var body=RememberedDialogueMonitor.ReadAt(current,capturedClientRegion.Location);
            if(body==null){reason="current_body_unconfirmed";return null;}
            foreach(var anchor in candidates)
            {
                var comparison=RememberedDialogueMonitor.CompareBody(anchor.Body,body,geometryTolerancePx);
                reason=comparison.Reason;
                bool same=comparison.Content==MonitoredRowEvidence.Content.Same;
                if(!same)continue;
                var result=Get(anchor.Key);
                if(result==null)continue;
                result.PanelCacheLayer="L2";result.PanelCacheSourceRequestId??=anchor.RequestId;
                result.PanelCacheEvidence=reason;return result;
            }
            // 原箭頭例外只核對最近面板；不要為每個失敗正文候選重複解碼兩張RGB。
            var latest=candidates[0];
            if(latest.Body.Domain==capturedClientRegion)
            {
                using var stream=new MemoryStream(latest.Png,false);using var previous=new Bitmap(stream);
                if(SameArrowAnimation(previous,current,out reason) && Get(latest.Key) is {} arrow)
                {
                    arrow.PanelCacheLayer="L2";arrow.PanelCacheSourceRequestId??=latest.RequestId;
                    arrow.PanelCacheEvidence=reason;return arrow;
                }
            }
            return null;
        }

        // 完全相同的當前PNG與已證明模板可以直接取回；這仍是L3，不是含數值的L1譯文。
        internal GeminiResult GetProvenBattleTemplate(string key,string context,Rectangle capturedClientRegion)
            => templates.TryGetValue(key,out var cached) && !capturedClientRegion.IsEmpty && cached.Context==context &&
                cached.Geometry==capturedClientRegion && Get(cached.SourceKey)!=null ? cached.Result : null;

        // 只由已指定「戰鬥」的記憶區域呼叫。模板是衍生資料，不放回L1原始譯文表。
        // 同一模板的完全相同當幀可直接取回；新圖最多核對兩個近期同來源原始面板。
        internal GeminiResult GetBattleVariant(string key, string context, Bitmap current, int geometryTolerancePx,
            Rectangle capturedClientRegion, out string reason)
        {
            reason="no_matching_battle_anchor";
            if(capturedClientRegion.IsEmpty || capturedClientRegion.Size!=current.Size){reason="captured_client_geometry_unavailable";return null;}
            if(GetProvenBattleTemplate(key,context,capturedClientRegion) is {} cached)
            {reason="exact_current_image_of_proven_template";return cached;}
            foreach(var anchor in anchors.Where(a=>a.Context==context && Get(a.Key)!=null).Reverse().Take(2))
            {
                var raw=Get(anchor.Key);if(raw==null)continue;
                using var stream=new MemoryStream(anchor.Png,false);using var previous=new Bitmap(stream);
                var template=BattleMessageTemplate.TryDeriveAt(previous,current,raw.Text,geometryTolerancePx,
                    anchor.Body.Domain.Location,capturedClientRegion.Location,out reason);
                // 2026-12-08 Steve Peng：舊Log只留下最後一次拒絕，無法歸屬真正受檢的父項。
                DiagnosticLog.Write("panel.battle_anchor_checked",new{source_key=anchor.Key,source_request_id=anchor.RequestId,
                    reason,reused=template!=null,raw_numeric_spans=System.Text.RegularExpressions.Regex.Matches(raw.Text,"[0-9０-９]+").Count});
                if(template==null)continue;
                var result=new GeminiResult{Text=template.Text,ProviderName=raw.ProviderName,ModelName=raw.ModelName,
                    HttpStatus=200,ReusedEffectiveRequest=true,PanelCacheLayer="L3",PanelCacheSourceKey=raw.PanelCacheSourceKey??anchor.Key,
                    PanelCacheSourceRequestId=raw.PanelCacheSourceRequestId??anchor.RequestId,PanelCacheOriginalText=raw.Text,
                    PanelCacheEvidence=Newtonsoft.Json.JsonConvert.SerializeObject(template)};
                foreach(var expired in templates.Where(pair=>Get(pair.Value.SourceKey)==null).Select(pair=>pair.Key).ToArray())templates.Remove(expired);
                if(templates.Count>=MaxAnchors && !templates.ContainsKey(key))templates.Remove(templates.Keys.First());
                templates[key]=(context,result.PanelCacheSourceKey,capturedClientRegion,result);return result;
            }
            return null;
        }

        internal GeminiResult GetArrowVariant(string context, Bitmap current, out string reason)
        {
            reason="no_matching_source_anchor";
            if(previousPanel is not { } prior || prior.Context!=context || Get(prior.Key) is not { } result)return null;
            try
            {
                using var stream=new MemoryStream(prior.Png,false);using var before=new Bitmap(stream);
                return SameArrowAnimation(before,current,out reason)?result:null;
            }
            catch(Exception ex) when(ex is ArgumentException || ex is ExternalException || ex is OverflowException)
            {reason="source_evidence_unavailable";return null;}
        }

        // ponytail: 僅處理同位置彩色箭頭的顏色動畫；移位、閃滅及一般背景變動仍回快取未命中。
        // 原尺寸與座標須相同，完整前景形狀一致，所有RGB差異須位於同一個已成形箭頭的實際筆畫。
        // 箭頭以外的單一像素、數字或附點改變均拒絕，不使用全圖相似百分比。
        internal static bool SameArrowAnimation(Bitmap before, Bitmap current, out string reason)
        {
            reason="source_geometry_unavailable";
            if(before.Size!=current.Size || (long)before.Width*before.Height>2_000_000)return false;
            int width=before.Width;
            var a=ReadRgb(before);var b=ReadRgb(current);
            var changes=Enumerable.Range(0,a.Length).Where(i=>a[i]!=b[i]).ToArray();
            if(changes.Length==0){reason="identical_pixels";return false;}
            int background=a.GroupBy(x=>x).MaxBy(g=>g.Count()).Key;
            if(background!=b.GroupBy(x=>x).MaxBy(g=>g.Count()).Key){reason="background_changed";return false;}
            var region=new TranslationRegion {Kind=RegionKind.Dialogue,PanelColorArgb=background,
                DetectorTextAreas=new List<RectangleF>{new(0,0,1,1)}};
            var first=RegionChangeDetector.Analyze(before,region,monitored:true,preserveResolution:true);
            var next=RegionChangeDetector.Analyze(current,region,monitored:true,preserveResolution:true);
            if(!first.HasText || !next.HasText || !RegionChangeDetector.Same(first,next))
            {reason="foreground_changed_or_unconfirmed";return false;}
            var components=RegionChangeDetector.Components(first).Where(points=>points.Any(p=>p.Y*width+p.X==changes[0])).ToArray();
            if(components.Length!=1){reason="changed_component_unconfirmed";return false;}
            var pointer=components[0];var pixels=pointer.Select(p=>p.Y*width+p.X).ToHashSet();
            if(changes.Any(i=>!pixels.Contains(i))){reason="non_pointer_pixels_changed";return false;}
            byte MainColour(RegionChangeDetector.Feature f)=>pointer.GroupBy(p=>f.Colors[p.Y*width+p.X]).MaxBy(g=>g.Count()).Key;
            if(MainColour(first)<=1 || MainColour(next)<=1){reason="coloured_pointer_unconfirmed";return false;}
            var bounds=RegionCursorAnalysis.ComponentBounds(pointer);
            var vertical=pointer.Select(p=>new Point(p.Y,p.X)).ToList();
            if(!RegionCursorAnalysis.IsPointer(pointer,bounds) &&
                !RegionCursorAnalysis.IsPointer(vertical,RegionCursorAnalysis.ComponentBounds(vertical)))
            {reason="pointer_shape_unconfirmed";return false;}
            reason=$"same_coloured_pointer_shape; bounds={bounds}; changed_pixels={changes.Length}";return true;
        }

        private static int[] ReadRgb(Bitmap image)
        {
            var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            try
            {
                var row=new byte[image.Width*3];var pixels=new int[image.Width*image.Height];
                for(int y=0;y<image.Height;y++)
                {
                    Marshal.Copy(bits.Scan0+y*bits.Stride,row,0,row.Length);
                    for(int x=0;x<image.Width;x++)pixels[y*image.Width+x]=row[x*3]|row[x*3+1]<<8|row[x*3+2]<<16;
                }
                return pixels;
            }
            finally {image.UnlockBits(bits);}
        }
    }
}
