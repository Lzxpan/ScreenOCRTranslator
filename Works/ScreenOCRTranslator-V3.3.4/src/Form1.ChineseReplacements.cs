using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private ChineseReplacementRule[] chineseRules;
        private string chineseRulesDisk;
        private string chineseRulesVersion;
        private readonly HashSet<string> chineseAppliedLogged = new(StringComparer.Ordinal);
        private readonly DataGridView chineseGrid = new() { Dock=DockStyle.Fill, ReadOnly=true, AllowUserToAddRows=false,
            AllowUserToDeleteRows=false, MultiSelect=false, SelectionMode=DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor=Color.White };
        private readonly Label chineseStatus = new() { Dock=DockStyle.Bottom, Height=34, AutoEllipsis=true };
        private string ChineseRulesFile => Path.Combine(Path.GetDirectoryName(profileStore.FilePath),"chinese-replacements.json");

        private ChineseReplacementRule[] LoadChineseRules()
        {
            if(chineseRules!=null)return chineseRules;
            string file=ChineseRulesFile;
            if(File.Exists(file)&&new FileInfo(file).Length>256*1024)throw new ArgumentException("中文替換檔超過256 KiB，原檔保留。");
            string json=File.Exists(file)?File.ReadAllText(file):null;
            var rules=json==null?Array.Empty<ChineseReplacementRule>():JsonConvert.DeserializeObject<ChineseReplacementRule[]>(json);
            ChineseReplacementRules.Validate(rules);chineseRulesDisk=json;
            chineseRulesVersion=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json??"[]")));
            return chineseRules=rules;
        }
        private string PresentChinese(string raw,string gameId,string regionId,string category)
        {
            if(string.IsNullOrEmpty(gameId))return raw;
            try
            {
                var rules=LoadChineseRules();
                string shown=ChineseReplacementRules.Apply(raw,rules,gameId,regionId,category,out int replacements,out int applicable,out string reason);
                // 每份規則版本最多記256個不同的實際修正；不因重繪每次輸出譯文或影格。
                if(chineseAppliedLogged.Count<256)
                {
                    string key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(gameId+"|"+regionId+"|"+category+"|"+raw)));
                    if(chineseAppliedLogged.Add(key))
                    {
                        DiagnosticLog.Write(replacements>0?"chinese_replacements.applied":"chinese_replacements.not_applied",
                            new {game_id=gameId,region_id=regionId,category,rule_version=chineseRulesVersion,content_hash=key,replacement_count=replacements,
                                applicable_rules=applicable,reason,api_request=false});
                    }
                }
                return shown;
            }
            catch(Exception e) when(e is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
            { SafeStatus("中文替換未套用，原始譯文保留："+e.GetType().Name);return raw; }
        }
        // 2026-12-06 Steve Peng：僅保存本機顯示規則；原文詞彙prompt、API原回覆、cache及journal完全不寫回。
        // 輸入需含穩定Game/Region身分；保存成功立即從raw重新呈現，沒有擷取或HTTP動作。
        private void SaveChineseRules(ChineseReplacementRule[] rules)
        {
            ChineseReplacementRules.Validate(rules);
            string current=File.Exists(ChineseRulesFile)?File.ReadAllText(ChineseRulesFile):null;
            if(current!=chineseRulesDisk)throw new InvalidOperationException("中文替換已由其他操作修改，請重新開啟後再保存。");
            string json=JsonConvert.SerializeObject(rules.OrderBy(r=>r.Id).ToArray(),Formatting.Indented);
            if(System.Text.Encoding.UTF8.GetByteCount(json)>256*1024)throw new ArgumentException("中文替換檔超過256 KiB，請減少規則或文字；原檔保留。");
            TestServiceSettings.WriteAtomic(ChineseRulesFile,json);chineseRulesDisk=json;chineseRules=rules;
            string version=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));
            chineseRulesVersion=version;chineseAppliedLogged.Clear();
            DiagnosticLog.Write("chinese_replacements.changed",new {version,count=rules.Length,api_request=false});
            RenderChineseRules();RefreshChinesePresentation();
            SafeStatus("中文替換規則已保存；沒有呼叫API，原始譯文仍保留。");
        }
        private void RefreshChinesePresentation()
        {
            if(gameTranslationRaw!=null&&gameTranslationOrigin!=null)
            {
                string shown=PresentChinese(gameTranslationRaw,gameTranslationOrigin.GameId,gameTranslationOrigin.RegionId,gameTranslationCategory);
                gameTranslationText.Text=shown.ReplaceLineEndings(Environment.NewLine);
                gameTranslationInfo.Text=gameTranslationInfoRaw+(shown!=gameTranslationRaw?" · 人工修正版":"");
            }
            translationReader?.SetChinesePresenter(PresentChinese,true,showCorrections:true);
            RefreshMessageJournalForGame();
        }
        private void RenderChineseRules()
        {
            if(chineseGrid.Columns.Count==0)return;
            // 2026-12-06 Steve Peng：重建可能改變列順序，以規則ID保留選取，避免後續修改／停用／刪除誤用第一筆。
            string selectedId=(chineseGrid.CurrentRow?.Tag as ChineseReplacementRule)?.Id;
            chineseGrid.Rows.Clear();
            try
            {
                foreach(var r in LoadChineseRules())
                {
                    var game=profileDocument.Profiles.FirstOrDefault(p=>p.Id==r.GameId);
                    string scope=r.GameId==null?"全部遊戲（不含文章）":game?.Name??"遊戲設定已不存在";
                    if(r.RegionId!=null)scope+="／"+(game?.Regions.FirstOrDefault(p=>p.Id==r.RegionId)?.Name??"原區域");
                    if(r.Category!=null)scope+="／"+r.Category;
                    int index=chineseGrid.Rows.Add(r.Source,r.Target,scope,r.Partial?"部分字串":"整行／整項",r.Enabled?"啟用":"停用");
                    chineseGrid.Rows[index].Tag=r;
                }
                var selected=chineseGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row=>(row.Tag as ChineseReplacementRule)?.Id==selectedId);
                if(selected!=null)chineseGrid.CurrentCell=selected.Cells[0];
                chineseStatus.Text="修改會立即套用，不會重新送出翻譯。指定遊戲或區域的規則優先；同時符合時先替換較長的詞句。";
            }
            catch(Exception e) when(e is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
            {chineseStatus.Text="中文替換無法載入，原檔保留："+e.GetType().Name;}
        }
        private Control BuildChineseReplacementPage()
        {
            var page=new Panel {Dock=DockStyle.Fill};
            var tools=new FlowLayoutPanel {Dock=DockStyle.Top,Height=38,WrapContents=false};
            var add=new Button {Text="新增中文替換",AutoSize=true,Height=30};
            var edit=new Button {Text="修改",AutoSize=true,Height=30};
            var toggle=new Button {Text="啟用／停用",AutoSize=true,Height=30};
            var delete=new Button {Text="刪除",AutoSize=true,Height=30};
            ChineseReplacementRule Selected()=>chineseGrid.CurrentRow?.Tag as ChineseReplacementRule;
            add.Click+=(_,_)=>EditChineseReplacement(null,"",SavedGame?.Id);
            edit.Click+=(_,_)=>{if(Selected() is {} r)EditChineseReplacement(r);else SafeStatus("請先選擇中文替換規則。");};
            void Change(bool remove)
            {
                if(Selected() is not {} r)return;
                if(remove&&MessageBox.Show(this,"刪除此中文替換？原始譯文會恢復。","中文替換",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                try{SaveChineseRules(LoadChineseRules().Where(x=>!remove||x.Id!=r.Id).Select(x=>x.Id==r.Id?x with{Enabled=!x.Enabled}:x).ToArray());}
                catch(Exception e){chineseStatus.Text="未保存："+e.Message;}
            }
            toggle.Click+=(_,_)=>Change(false);delete.Click+=(_,_)=>Change(true);
            tools.Controls.AddRange(new Control[]{add,edit,toggle,delete});
            foreach(string title in new[]{"目前錯誤中文","希望替換中文","適用範圍","比對方式","狀態"})chineseGrid.Columns.Add(title,title);
            page.Controls.Add(chineseGrid);page.Controls.Add(tools);page.Controls.Add(chineseStatus);
            page.VisibleChanged+=(_,_)=>{if(page.Visible){chineseRules=null;RenderChineseRules();}};
            return page;
        }

        private void ReaderJournalChineseReplacement(MessageJournalRow row,string selected)
        {
            if(!messageJournal.TryGetValue(row.Id,out var accepted)||accepted!=row)return;
            RequestChineseCorrection(selected,row.Text,row.GameId,row.RegionId,row.Category);
        }
        private void ReaderChineseReplacement(TranslationReaderState.Entry entry,string selected)
            =>RequestChineseCorrection(selected,string.Join(Environment.NewLine,entry.Lines),entry.GameId,entry.RegionId,entry.Category);
        private void ReaderOriginalGlossary(TranslationReaderState.Entry entry,string selected)
        {
            using var original=TranslationReaderForm.Decode(entry.SourcePng);
            AddGlossaryTermFromEvidence(this,"",selected,original,profileDocument.Profiles.FirstOrDefault(p=>p.Id==entry.GameId));
        }
        // 2026-12-06 Steve Peng：反白中文採用該份譯文的遊戲，預設整款遊戲，不繼承當前區域／分類。
        private void RequestChineseCorrection(string selected,string raw,string gameId,string regionId=null,string category=null)
        {
            selected=selected?.Trim();
            if(string.IsNullOrWhiteSpace(selected)||raw==null){SafeStatus("請先反白需要修正的中文。");return;}
            if(!profileDocument.Profiles.Any(p=>p.Id==gameId))
            {SafeStatus("無法確認這筆譯文所屬遊戲，請到「詞彙表」選擇適用遊戲。");return;}
            if(!raw.Contains(selected,StringComparison.Ordinal))
            {
                // 已顯示的人工譯名只有唯一且確實適用的規則才直接開啟修改，不猜測原詞。
                ChineseReplacementRule[] existing;
                try{existing=LoadChineseRules().Where(r=>r.Enabled&&r.Target==selected&&
                    ChineseReplacementRules.Apply(raw,new[]{r},gameId,regionId,category)!=raw).ToArray();}
                catch(Exception e) when(e is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
                {SafeStatus("中文替換無法編輯，原檔保留："+e.GetType().Name);return;}
                if(existing.Length==1)
                {DiagnosticLog.Write("chinese_replacements.edit_requested",new {game_id=gameId,rule_id=existing[0].Id,mode="edit_existing",api_request=false});EditChineseReplacement(existing[0],previewContext:(raw,gameId,regionId,category));return;}
                SafeStatus("選取內容無法唯一對應原詞；請到「詞彙表」→「中文譯文替換」修改規則。");return;
            }
            DiagnosticLog.Write("chinese_replacements.edit_requested",new {game_id=gameId,selected_characters=selected.Length,scope="game",api_request=false});
            EditChineseReplacement(null,selected,gameId,previewContext:(raw,gameId,regionId,category));
        }
        private static string ChineseReplacementReason(string reason) => reason switch
        {
            "matched"=>"已命中", "no_rules"=>"沒有替換規則", "rules_disabled"=>"規則已停用",
            "game_scope_mismatch"=>"適用遊戲不同", "region_scope_mismatch"=>"限定區域不同", "category_scope_mismatch"=>"內容類型不同",
            "whole_line_mismatch"=>"原詞只是行內一部分，請選部分字串替換", "source_not_found"=>"原始譯文找不到指定字串",
            "numeric_guard"=>"替換會改動數字或分組，已保留原文", "invalid_game_source"=>"沒有可信的遊戲來源", "no_text"=>"沒有原始譯文",
            _=>"適用範圍不符"
        };
        private void EditChineseReplacement(ChineseReplacementRule existing,string sourceText="",string gameId=null,string regionId=null,string category=null,
            (string Raw,string GameId,string RegionId,string Category)? previewContext=null)
        {
            ChineseReplacementRule[] original;
            try{original=LoadChineseRules().ToArray();}
            catch(Exception e){SafeStatus("中文替換無法編輯，原檔保留："+e.GetType().Name);return;}
            if(existing!=null){sourceText=existing.Source;gameId=existing.GameId;regionId=existing.RegionId;category=existing.Category;}
            using var dialog=CreateProfileDialog(existing==null?"修正中文譯文":"修改中文替換",480);
            // 新編輯器使用標準對話窗，提供可辨認的獨立視窗與輸入焦點；不改既有框選／設定對話窗。
            dialog.ShowInTaskbar=true;
            dialog.ClientSize=new Size(590,480);
            var source=new TextBox {Name="chineseSource",Text=sourceText,MaxLength=160,Bounds=new Rectangle(160,20,400,27)};
            var target=new TextBox {Name="chineseTarget",Text=existing?.Target??"",MaxLength=160,Bounds=new Rectangle(160,58,400,27)};
            source.AccessibleName="目前錯誤的中文";target.AccessibleName="希望替換的中文";
            var scope=new ComboBox {Name="chineseGameScope",DropDownStyle=ComboBoxStyle.DropDownList,DisplayMember="Name",Bounds=new Rectangle(160,96,400,27)};
            scope.Items.Add("全部遊戲（不含文章）");scope.Items.AddRange(profileDocument.Profiles.Cast<object>().ToArray());
            scope.SelectedItem=gameId==null&&existing!=null?scope.Items[0]:profileDocument.Profiles.FirstOrDefault(p=>p.Id==gameId);
            var region=new ComboBox {Name="chineseRegionScope",DropDownStyle=ComboBoxStyle.DropDownList,DisplayMember="Name",Bounds=new Rectangle(160,134,400,27)};
            scope.AccessibleName="適用遊戲";region.AccessibleName="限定記憶區域";
            void Regions()
            {
                region.Items.Clear();region.Items.Add("此遊戲所有區域");
                if(scope.SelectedItem is GameProfile game)region.Items.AddRange(game.Regions.Cast<object>().ToArray());
                region.SelectedItem=region.Items.OfType<TranslationRegion>().FirstOrDefault(r=>r.Id==regionId);
                if(region.SelectedIndex<0&&regionId!=null){region.Items.Add("原區域（設定已不存在，保留限定）");region.SelectedIndex=region.Items.Count-1;}
                if(region.SelectedIndex<0)region.SelectedIndex=0;
            }
            scope.SelectedIndexChanged+=(_,_)=>{regionId=null;Regions();};Regions();
            var type=new ComboBox {Name="chineseCategoryScope",DropDownStyle=ComboBoxStyle.DropDownList,Bounds=new Rectangle(160,172,190,27)};
            type.AccessibleName="限定內容類型";
            type.Items.Add("所有內容類型");type.Items.AddRange(MessageCategories);type.SelectedItem=category??"所有內容類型";
            if(type.SelectedIndex<0&&category!=null){type.Items.Add(category);type.SelectedItem=category;}
            if(type.SelectedIndex<0)type.SelectedIndex=0;
            // 2026-12-08 Steve Peng：既有模式不改；反白行內文字的新規則才預選部分替換，完整行維持整行模式。
            // callback只有字串沒有選取位置；同詞也出現於完整行時保守採整行，由真實預覽及使用者確認。
            var partial=new CheckBox {Name="chinesePartial",Text="部分字串替換（未勾選時比對整行）",Checked=existing?.Partial??
                (previewContext is {} evidence&&!ChineseReplacementRules.IsWholeLine(evidence.Raw,sourceText)),Bounds=new Rectangle(160,210,400,26)};
            var preview=new TextBox {Name="chinesePreview",AccessibleName="修正前後預覽",ReadOnly=true,Bounds=new Rectangle(160,246,400,116),Multiline=true,ScrollBars=ScrollBars.Vertical};
            var status=new Label {Text="預設套用此遊戲所有區域。數字維持原樣；替換後的文字不會再套用其他規則。儲存不會送出翻譯。",Bounds=new Rectangle(16,374,545,42)};
            ChineseReplacementRule Candidate()=>new(existing?.Id??Guid.NewGuid().ToString("N"),source.Text.Trim(),target.Text.Trim(),
                (scope.SelectedItem as GameProfile)?.Id,scope.SelectedItem is GameProfile?region.SelectedIndex==0?null:(region.SelectedItem as TranslationRegion)?.Id??regionId:null,
                type.SelectedIndex==0?null:type.SelectedItem as string,partial.Checked,existing?.Enabled??true);
            string Preview()
            {
                string mode=partial.Checked?"部分字串":"整行／整項";
                if(previewContext is not {} sample){preview.Text="尚無對應原始譯文可預覽；保存後依適用範圍使用。";return "規則已保存；目前沒有來源可預覽。";}
                try
                {
                    if(scope.SelectedIndex<0)throw new ArgumentException("請選擇適用遊戲。");
                    var rule=Candidate();var proposed=original.Where(r=>r.Id!=rule.Id).Append(rule).ToArray();
                    ChineseReplacementRules.Validate(proposed);
                    string shown=ChineseReplacementRules.Apply(sample.Raw,proposed,sample.GameId,sample.RegionId,sample.Category,out int count,out _,out string reason);
                    ChineseReplacementRules.Apply(sample.Raw,new[]{rule},sample.GameId,sample.RegionId,sample.Category,out int ruleCount,out _,out string ruleReason);
                    preview.Text="原始："+sample.Raw+Environment.NewLine+"替換後："+shown+Environment.NewLine+
                        "模式："+mode+"；目前共替換 "+count+" 處；此規則單獨核對 "+ruleCount+" 處（"+ChineseReplacementReason(ruleReason)+"）。";
                    if(ruleCount==0)return "規則已保存，但此規則目前未命中："+ChineseReplacementReason(ruleReason)+"。沒有呼叫API。";
                    return count>0?"已保存；目前內容套用 "+count+" 處。原始譯文保留，沒有呼叫API。":
                        "規則已保存，但目前內容未命中："+ChineseReplacementReason(reason)+"。沒有呼叫API。";
                }
                catch(ArgumentException e){preview.Text="原始："+sample.Raw+Environment.NewLine+"模式："+mode+Environment.NewLine+e.Message;return "規則未能預覽："+e.Message;}
            }
            source.TextChanged+=(_,_)=>Preview();target.TextChanged+=(_,_)=>Preview();partial.CheckedChanged+=(_,_)=>Preview();
            scope.SelectedIndexChanged+=(_,_)=>Preview();region.SelectedIndexChanged+=(_,_)=>Preview();type.SelectedIndexChanged+=(_,_)=>Preview();Preview();
            var save=new Button {Text="保存",DialogResult=DialogResult.None,Bounds=new Rectangle(382,426,84,30)};
            var cancel=new Button {Text="取消",DialogResult=DialogResult.Cancel,Bounds=new Rectangle(476,426,84,30)};
            for(int i=0;i<5;i++)dialog.Controls.Add(new Label {Text=new[]{"目前錯誤的中文","希望替換的中文","適用遊戲","限定記憶區域","限定內容類型"}[i],Bounds=new Rectangle(16,23+i*38,140,25)});
            dialog.Controls.Add(new Label {Text="修正預覽",Bounds=new Rectangle(16,249,140,25)});
            dialog.Controls.AddRange(new Control[]{source,target,scope,region,type,partial,preview,status,save,cancel});dialog.AcceptButton=save;dialog.CancelButton=cancel;
            save.Click+=(_,_)=>
            {
                try
                {
                    if(scope.SelectedIndex<0)throw new ArgumentException("請選擇適用遊戲，或明確選全部遊戲。");
                    var rule=Candidate();string feedback=Preview();
                    SaveChineseRules(original.Where(r=>r.Id!=rule.Id).Append(rule).ToArray());
                    SafeStatus(feedback);
                    var selected=chineseGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row=>(row.Tag as ChineseReplacementRule)?.Id==rule.Id);
                    if(selected!=null)chineseGrid.CurrentCell=selected.Cells[0];
                    dialog.DialogResult=DialogResult.OK;
                }
                catch(Exception e){status.Text="未保存："+e.Message;}
            };
            var reader=translationReader;bool top=reader is {IsDisposed:false,TopMost:true};if(top)reader.TopMost=false;
            try{dialog.ShowDialog(this);}finally{if(top&&!reader.IsDisposed)reader.TopMost=true;}
        }
    }
}
