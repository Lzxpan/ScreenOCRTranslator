using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenOCRTranslator
{
    // 2026-12-06 Steve Peng：本機中文呈現規則與送入API的原文詞彙分開，null GameId只表示全部遊戲。
    internal sealed record ChineseReplacementRule(string Id, string Source, string Target,
        string GameId = null, string RegionId = null, string Category = null, bool Partial = false, bool Enabled = true);

    internal static class ChineseReplacementRules
    {
        private static bool Id(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;
        private static bool Same(string a, string b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        // 數字連同相鄰標記與分隔保留，不列舉半形／全形負號或各語系標點；不跨文字與控制字元。
        private static string[] Numbers(string text) => Regex.Matches(text,@"[^\p{L}\p{M}\p{C}]+",RegexOptions.NonBacktracking)
            .Select(match=>match.Value.Trim()).Where(value=>value.Any(char.IsDigit)).ToArray();
        private static int Specificity(ChineseReplacementRule r) => (r.GameId != null ? 4 : 0) + (r.RegionId != null ? 2 : 0) + (r.Category != null ? 1 : 0);

        // 2026-12-08 Steve Peng：預覽、診斷與實際替換共用範圍核對；不改既有規則或字串匹配方式。
        private static string ScopeMismatch(ChineseReplacementRule rule,string gameId,string regionId,string category) =>
            rule.GameId!=null&&!Same(rule.GameId,gameId)?"game_scope_mismatch":
            rule.RegionId!=null&&!Same(rule.RegionId,regionId)?"region_scope_mismatch":
            rule.Category!=null&&rule.Category!=category?"category_scope_mismatch":null;
        internal static bool IsWholeLine(string raw,string selected) => raw!=null && selected!=null &&
            raw.Split(new[]{'\r','\n'},StringSplitOptions.None).Any(line=>line.Trim()==selected);

        // 功能：驗證有限規則；輸入為保存／載入資料，無效時拋ArgumentException，不改原檔。
        // 同作用域原詞不得重複，數字序列不可改；循環只在可同時適用的作用域內拒絕。
        internal static void Validate(ChineseReplacementRule[] rules)
        {
            if (rules == null || rules.Length > 200) throw new ArgumentException("中文替換最多200筆，原檔保留。");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rules)
            {
                if (r == null || !Id(r.Id) || !ids.Add(r.Id)) throw new ArgumentException("中文替換規則身分重複或無效。");
                if (string.IsNullOrWhiteSpace(r.Source) || string.IsNullOrWhiteSpace(r.Target) || r.Source.Length > 160 || r.Target.Length > 160 ||
                    r.Source.Any(char.IsControl) || r.Target.Any(char.IsControl) || r.Source == r.Target)
                    throw new ArgumentException("請填入不同的原中文與指定中文，每欄最多160字，不含換行。");
                if (r.GameId != null && !Id(r.GameId) || r.RegionId != null && (!Id(r.RegionId) || r.GameId == null) ||
                    r.Category != null && (string.IsNullOrWhiteSpace(r.Category) || r.Category.Length > 64 || r.Category.Any(char.IsControl)))
                    throw new ArgumentException("中文替換的遊戲、區域或內容類型無效。");
                if (!Numbers(r.Source).SequenceEqual(Numbers(r.Target))) throw new ArgumentException("中文替換不能更改原始數字或分組，請只修正名稱或文字。");
                if (r.Partial && Numbers(r.Source).Length>0) throw new ArgumentException("部分字串替換請只選文字，避免拆開較長數字。");
            }
            for(int i=0;i<rules.Length;i++)
                for(int j=i+1;j<rules.Length;j++)
                    if (Same(rules[i].GameId,rules[j].GameId) && Same(rules[i].RegionId,rules[j].RegionId) && rules[i].Category==rules[j].Category &&
                        rules[i].Source==rules[j].Source && rules[i].Partial==rules[j].Partial)
                        throw new ArgumentException("同一範圍已有相同原中文及比對方式，請修改既有規則。");
            // ponytail: 最多200筆，僅保存／載入時沿原詞檢查；大量規則才需要預建索引。
            int workRemaining=40000;
            foreach(var start in rules.Where(r=>r.Enabled))
            {
                bool Cycle(string text,string game,string region,string category,HashSet<string> path)
                {
                    if(--workRemaining<0)throw new ArgumentException("中文替換鏈結過於複雜，請減少互相引用的規則。");
                    foreach(var next in rules.Where(r=>r.Enabled && r.Source==text))
                    {
                        if (game!=null && next.GameId!=null && !Same(game,next.GameId) || region!=null && next.RegionId!=null && !Same(region,next.RegionId) ||
                            category!=null && next.Category!=null && category!=next.Category) continue;
                        if (path.Contains(next.Id)) return true;
                        path.Add(next.Id);
                        bool found=Cycle(next.Target,game??next.GameId,region??next.RegionId,category??next.Category,path);
                        path.Remove(next.Id); if(found)return true;
                    }
                    return false;
                }
                if(Cycle(start.Target,start.GameId,start.RegionId,start.Category,new HashSet<string>(StringComparer.OrdinalIgnoreCase){start.Id}))
                    throw new ArgumentException("中文替換形成循環，請修改原詞或指定中文。");
            }
        }

        // 功能：只掃原始譯文一次；輸出是顯示副本，不回寫API、歷史或快取，也不送請求。
        // 整行模式僅匹配該實際換行內去除首尾空白的完整文字；不猜測視覺換行或語意項目。
        internal static string Apply(string original, ChineseReplacementRule[] rules, string gameId, string regionId, string category)
            =>Apply(original,rules,gameId,regionId,category,out _);
        internal static string Apply(string original, ChineseReplacementRule[] rules, string gameId, string regionId, string category,out int replacementCount)
            =>Apply(original,rules,gameId,regionId,category,out replacementCount,out _,out _);
        internal static string Apply(string original, ChineseReplacementRule[] rules, string gameId, string regionId, string category,
            out int replacementCount,out int applicableCount,out string reason)
        {
            replacementCount=applicableCount=0;reason="no_rules";
            if(rules==null || rules.Length==0)return original;
            if(!Id(gameId)){reason="invalid_game_source";return original;}
            if(string.IsNullOrEmpty(original)){reason="no_text";return original;}
            var applicable=rules.Where(r=>r.Enabled && ScopeMismatch(r,gameId,regionId,category)==null)
                .OrderByDescending(Specificity).ThenByDescending(r=>r.Source.Length).ThenBy(r=>r.Partial).ThenBy(r=>r.Id,StringComparer.Ordinal).ToArray();
            applicableCount=applicable.Length;
            if(applicable.Length==0)
            {
                reason=!rules.Any(r=>r.Enabled)?"rules_disabled":string.Join(",",rules.Where(r=>r.Enabled)
                    .Select(r=>ScopeMismatch(r,gameId,regionId,category)).Distinct().OrderBy(value=>value,StringComparer.Ordinal));
                return original;
            }
            var result=new StringBuilder(original.Length);
            int lineStart=0;
            while(lineStart<original.Length)
            {
                int end=lineStart;while(end<original.Length && original[end]!='\r' && original[end]!='\n')end++;
                int first=lineStart,last=end;while(first<last&&char.IsWhiteSpace(original[first]))first++;while(last>first&&char.IsWhiteSpace(original[last-1]))last--;
                int i=lineStart;
                while(i<end)
                {
                    var match=applicable.FirstOrDefault(r=>i+r.Source.Length<=end &&
                        (r.Partial || i==first && r.Source.Length==last-first) && original.AsSpan(i,r.Source.Length).SequenceEqual(r.Source));
                    if(match==null)result.Append(original[i++]);
                    else{result.Append(match.Target);i+=match.Source.Length;replacementCount++;}
                }
                while(end<original.Length && (original[end]=='\r'||original[end]=='\n'))result.Append(original[end++]);
                lineStart=end;
            }
            string shown=result.ToString();
            if(shown==original)
            {
                reason=applicable.Any(rule=>original.Contains(rule.Source,StringComparison.Ordinal))?"whole_line_mismatch":"source_not_found";
                return original;
            }
            // 部分字串可能在實際正文邊界改動小數／分數；以完整輸出再核對，失敗保留原譯文。
            if(Numbers(original).SequenceEqual(Numbers(shown))){reason="matched";return shown;}
            replacementCount=0;reason="numeric_guard";return original;
        }
    }
}
