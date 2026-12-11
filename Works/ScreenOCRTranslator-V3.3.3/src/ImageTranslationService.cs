using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    internal sealed class TranslationDeferredException : Exception
    {
        public double RetryAfterSeconds { get; }
        public bool RequiresSettingsChange { get; }
        public DateTimeOffset? NotBefore { get; }

        public TranslationDeferredException(double seconds, bool requiresSettingsChange, string reason = null, DateTimeOffset? notBefore = null)
            : base(reason ?? (requiresSettingsChange ? "自動翻譯的 API Key 無法使用，請檢查設定。" : "自動翻譯正在等待服務冷卻。"))
        {
            RetryAfterSeconds = seconds;
            RequiresSettingsChange = requiresSettingsChange;
            NotBefore = notBefore;
        }
    }

    internal sealed class ImageTranslationService
    {
        internal static readonly AsyncLocal<Action<byte[]>> MonitorPayloadPreview = new();
        // 隔離診斷可覆寫存圖位置，是否保存仍由 log 開關決定。
        internal static string EncodedImageDirectory;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly object stateLock = new object();
        private readonly HashSet<(LlmProvider, string, string, string)> blocked = new HashSet<(LlmProvider, string, string, string)>();
        private readonly Dictionary<(LlmProvider, string, string, string), DateTimeOffset> cooldowns = new Dictionary<(LlmProvider, string, string, string), DateTimeOffset>();
        private readonly Queue<DateTimeOffset> attempts = new Queue<DateTimeOffset>();
        private readonly Func<LlmCredential, Bitmap, CancellationToken, string, Task<GeminiResult>> send;
        private readonly Func<DateTimeOffset> now;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly TimeProvider timeProvider;
        private readonly HttpClient openAiHttp;
        private readonly int minUsefulAttemptBudgetMs;
        private readonly int modelAttemptBudgetMs;
        private DateTimeOffset? lastAttempt;

        public Action<LlmCredential, GeminiResult> AttemptCompleted { get; set; }
        public Action<bool> RequestStateChanged { get; set; }
        public Action<string> Log { get; set; }

        public ImageTranslationService(
            Func<LlmCredential, Bitmap, CancellationToken, string, Task<GeminiResult>> send = null,
            Func<DateTimeOffset> now = null,
            Func<TimeSpan, CancellationToken, Task> delay = null, TimeProvider timeProvider = null, int minUsefulAttemptBudgetMs = 3000,
            int modelAttemptBudgetMs = 6000, HttpClient openAiHttp = null)
        {
            if(minUsefulAttemptBudgetMs<1)throw new ArgumentOutOfRangeException(nameof(minUsefulAttemptBudgetMs));
            if(modelAttemptBudgetMs<minUsefulAttemptBudgetMs||modelAttemptBudgetMs>300000)
                throw new ArgumentOutOfRangeException(nameof(modelAttemptBudgetMs));
            this.timeProvider=timeProvider??TimeProvider.System;
            this.minUsefulAttemptBudgetMs=minUsefulAttemptBudgetMs;
            this.modelAttemptBudgetMs=modelAttemptBudgetMs;
            this.openAiHttp = openAiHttp;
            this.send = send;
            this.now = now ?? this.timeProvider.GetUtcNow;
            this.delay = delay ?? ((duration, token) => Task.Delay(duration, this.timeProvider, token));
        }

        // 2026-10-02 Steve Peng：只有明確重新套用憑證設定才解除 401/403 停用；冷卻時間保留。
        public void ResetAutomaticCredentials()
        {
            lock (stateLock) blocked.Clear();
            DiagnosticLog.Write("llm.credentials_reset");
        }

        // 2026-10-02 Steve Peng：共用手動/自動請求與 fallback，回傳保留來源及 Retry-After 的結果。
        // image 由呼叫端持有，必須保留至 Task 完成；取消仍等實際 send 結束，避免重疊請求。
        // 自動模式的 budget 包含等候 gate、限流及所有供應商；取消不表示雲端停止計費。
        // 2026-12-07 Steve Peng：保留原19參數入口及預設灰階，既有已編譯呼叫端不因遊戲RGB參數失效。
        public Task<GeminiResult> TranslateAsync(Bitmap image, IReadOnlyList<LlmCredential> credentials,
            string prompt, CancellationToken token, bool automatic = false, int budgetMs = 15000,
            int minIntervalMs = 1000, int requestsPerMinute = 20, Action<string> progress = null, Action<string> validateResponse = null,
            string diagnosticOperation = null, int? outputTokenLimit = null, bool preserveImageResolution = false,
            Action<bool> requestStateChanged = null, IReadOnlyList<RectangleF> fastJapaneseAreas = null,
            Func<string, GeminiResult> completedLookup = null, Func<bool> reusableText = null, Action beforeHttpSend = null,
            Action<LlmCredential> admitted = null) => TranslateWithImageModeAsync(image,credentials,prompt,token,
                automatic,budgetMs,minIntervalMs,requestsPerMinute,progress,validateResponse,diagnosticOperation,
                outputTokenLimit,preserveImageResolution,requestStateChanged,fastJapaneseAreas,completedLookup,reusableText,beforeHttpSend,admitted);

        internal async Task<GeminiResult> TranslateWithImageModeAsync(Bitmap image, IReadOnlyList<LlmCredential> credentials,
            string prompt, CancellationToken token, bool automatic = false, int budgetMs = 15000,
            int minIntervalMs = 1000, int requestsPerMinute = 20, Action<string> progress = null, Action<string> validateResponse = null,
            string diagnosticOperation = null, int? outputTokenLimit = null, bool preserveImageResolution = false,
            Action<bool> requestStateChanged = null, IReadOnlyList<RectangleF> fastJapaneseAreas = null,
            Func<string, GeminiResult> completedLookup = null, Func<bool> reusableText = null, Action beforeHttpSend = null,
            Action<LlmCredential> admitted = null, bool preserveOriginalRgb = false)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (budgetMs < 1 || budgetMs > 300000) throw new ArgumentOutOfRangeException(nameof(budgetMs));
            if (minIntervalMs < 0 || minIntervalMs > 60000) throw new ArgumentOutOfRangeException(nameof(minIntervalMs));
            if (requestsPerMinute < 1 || requestsPerMinute > 1000) throw new ArgumentOutOfRangeException(nameof(requestsPerMinute));
            if (outputTokenLimit is < 256 or > 32768) throw new ArgumentOutOfRangeException(nameof(outputTokenLimit));
            token.ThrowIfCancellationRequested();
            if(automatic&&budgetMs<minUsefulAttemptBudgetMs)
                throw new TranslationDeferredException(0,true,"自動翻譯期限小於最低送出期限；請檢查期限設定。");
            var source = (credentials ?? Array.Empty<LlmCredential>()).Where(c => c != null).ToArray();
            var usable = source.Where(c => !string.IsNullOrWhiteSpace(c.ApiKey) && !string.IsNullOrWhiteSpace(c.Model))
                .Select(c => new LlmCredential { Provider = c.Provider, ApiKey = c.ApiKey, Model = c.Model, BaseUrl = c.BaseUrl, DisplayName = c.DisplayName }).ToArray();
            if (fastJapaneseAreas != null && (!automatic || usable.Length != 1 ||
                !(FastJapaneseTranslation.Supports(usable[0]) || DialogueTrialTranslation.Supports(usable[0]))))
                throw new ArgumentException("快速監看須使用指定的單一 OpenAI 模型。", nameof(credentials));
            diagnosticOperation ??= Guid.NewGuid().ToString("N");
            DiagnosticLog.RegisterSecrets(source.Select(c => c.ApiKey));
            DiagnosticLog.Write("translation.request", new { mode = automatic ? "automatic" : "manual", providers = usable.Select(c => new { provider = c.Provider.ToString(), model = c.Model }),
                budget_ms = automatic ? (int?)budgetMs : null, model_attempt_budget_ms = modelAttemptBudgetMs,
                min_interval_ms = minIntervalMs, requests_per_minute = requestsPerMinute }, diagnosticOperation);
            if (usable.Length == 0)
            { DiagnosticLog.Write("translation.not_sent", new { reason = "no_usable_credentials" }, diagnosticOperation); return Failure("請至少填入一組可用的 API Key 與模型"); }
            var secrets = source.Select(c => c.ApiKey).Where(k => !string.IsNullOrEmpty(k)).Distinct().OrderByDescending(k => k.Length).ToArray();
            void Status(string message) { try { progress?.Invoke(Redact(message, secrets)); }
                catch (Exception ex) { DiagnosticLog.Write("progress.callback_failed", new { exception_type = ex.GetType().Name }, diagnosticOperation); WriteLog("[進度] 提示無法更新。"); } }
            // 2026-10-07 Steve Peng：准入、delay 與總期限使用同一可測時鐘；總期限仍包含排隊與 fallback。
            long startedAt=timeProvider.GetTimestamp();
            double Remaining()=>budgetMs-timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
            using var budgetCancellation=new CancellationTokenSource(automatic?TimeSpan.FromMilliseconds(budgetMs):Timeout.InfiniteTimeSpan,timeProvider);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token,budgetCancellation.Token);
            bool entered = false;
            GeminiResult last = null;
            GeminiResult received = null;
            LlmCredential current = null;
            string pendingPrompt = null;
            bool formatRetryUsed = false;
            var requestTimer = System.Diagnostics.Stopwatch.StartNew();
            int attempt = 0;
            bool checkCompleted = automatic && send == null && validateResponse != null && reusableText != null && completedLookup != null;
            (OpenAiCompatibleClient Client, OpenAiCompatibleClient.PreparedChat Request, double Ms) PrepareLookup(LlmCredential credential, string requestPrompt)
            {
                if (!checkCompleted || credential.Provider != LlmProvider.OpenAI ||
                    !string.Equals(credential.BaseUrl?.TrimEnd('/'), OpenAiCompatibleClient.OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase))
                    return default;
                long started = timeProvider.GetTimestamp();
                var client = OpenAiClient(credential);
                var prepared = client.PrepareImage(image, deadline.Token, requestPrompt, automatic, WriteLog, diagnosticOperation,
                    outputTokenLimit, requestJson: true, preserveOriginalRgb: preserveOriginalRgb, fastJapaneseAreas, identifyRequest: true);
                return (client, prepared, timeProvider.GetElapsedTime(started).TotalMilliseconds);
            }

            GeminiResult Completed(OpenAiCompatibleClient.PreparedChat request)
            {
                if (request?.CacheKey is not string key || completedLookup(key) is not { } hit) return null;
                deadline.Token.ThrowIfCancellationRequested();
                try { validateResponse(hit.Text); }
                catch (FormatException)
                {
                    DiagnosticLog.Write("llm.effective_request_rejected", new { reason = "layout_format_invalid" }, diagnosticOperation);
                    return null;
                }
                if (!reusableText()) return null;
                DiagnosticLog.Write("llm.effective_request_reuse", new { model = hit.ModelName, validated = true, sent_to_llm = false }, diagnosticOperation);
                return hit;
            }
            // 2026-11-04 Steve Peng：已送出的備援輪失敗後由監看結束該頁；尚未送出的延後仍可以恢復。
            GeminiResult CompleteRound(GeminiResult result)
            {
                result.AutomaticProviderRoundFailed = automatic && attempt > 0 &&
                    (result.HttpStatus != 200 || !string.IsNullOrWhiteSpace(result.Error) || string.IsNullOrWhiteSpace(result.Text));
                return result;
            }
            try
            {
                var primaryPrepared = PrepareLookup(usable[0], prompt);
                if (Completed(primaryPrepared.Request) is { } primaryHit) return primaryHit;
                Status("翻譯中：排隊等待");
                DiagnosticLog.Write("llm.queue", null, diagnosticOperation);
                await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
                entered = true;
                DiagnosticLog.Write("llm.queue_ready",new {queue_wait_ms=requestTimer.Elapsed.TotalMilliseconds},diagnosticOperation);
                for (int credentialIndex = 0; credentialIndex < usable.Length; credentialIndex++)
                {
                    var credential = usable[credentialIndex];
                    string requestPrompt = pendingPrompt ?? prompt;
                    pendingPrompt = null;
                    deadline.Token.ThrowIfCancellationRequested();
                    var prepared = credentialIndex == 0 && requestPrompt == prompt ? primaryPrepared : PrepareLookup(credential, requestPrompt);
                    if ((credentialIndex != 0 || requestPrompt != prompt) && Completed(prepared.Request) is { } fallbackHit) return fallbackHit;
                    if (automatic && !Eligible(credential, now()))
                    { DiagnosticLog.Write("llm.skipped", new { provider = credential.Provider.ToString(), model = credential.Model, reason = "credential_blocked_or_cooling_down" }, diagnosticOperation); continue; }
                    if (automatic) await WaitForRateAsync(minIntervalMs, requestsPerMinute, deadline.Token, Status, diagnosticOperation,
                        Remaining).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    current = credential;
                    received = null;
                    bool hasNextCandidate = usable.Skip(credentialIndex + 1).Any(c => !automatic || Eligible(c, now()));
                    double remainingMs = Remaining();
                    // 2026-10-11 Steve Peng：原本首模型可用完整總期限，後續模型無法送出。
                    // 每個模型最多等待 6 秒；可容納兩次有效請求時，先留下一個可用模型的最低送出時間。
                    // 憑證順序、限速及總期限不變；忽略取消的 send 仍持有 gate，完成後才拒絕晚回覆並切換。
                    // ponytail: 只預留送出時間；下一模型的限速仍逐次准入，限速無法容納時延後整筆請求。
                    double reservedMs = automatic && hasNextCandidate && remainingMs >= minUsefulAttemptBudgetMs * 2.0
                        ? minUsefulAttemptBudgetMs : 0;
                    double attemptLimitMs = automatic ? Math.Min(modelAttemptBudgetMs - prepared.Ms, Math.Max(1, remainingMs - reservedMs)) : modelAttemptBudgetMs;
                    if (attemptLimitMs < 1)
                        throw new TranslationDeferredException(1, false, "圖片準備超過本次期限；尚未送出圖片。", now().AddSeconds(1));
                    long attemptStartedAt = timeProvider.GetTimestamp();
                    using var modelCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(attemptLimitMs), timeProvider);
                    using var attemptDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, modelCancellation.Token);
                    int attemptBeforeSend = attempt;
                    bool requestStarted = false;
                    var attemptTimer = System.Diagnostics.Stopwatch.StartNew();
                    void BeforeSend()
                    {
                        // 同步提示可能耗時或取消；完成通知後才做最後准入與計次。
                        Status("翻譯中：準備送出至 " + credential.DisplayName + "，等待回覆");
                        WriteLog(Redact("[嘗試] " + credential.DisplayName + " / " + credential.Model, secrets));
                        attemptDeadline.Token.ThrowIfCancellationRequested();
                        if(automatic)EnsureAdmission(Math.Min(Remaining(), attemptLimitMs - timeProvider.GetElapsedTime(attemptStartedAt).TotalMilliseconds),
                            TimeSpan.Zero,now(),diagnosticOperation,"before_http_send");
                        beforeHttpSend?.Invoke();
                        RecordAttempt();
                        DiagnosticLog.Write("llm.attempt", new { attempt = ++attempt, provider = credential.Provider.ToString(), model = credential.Model,
                            remaining_budget_ms=automatic?(double?)Remaining():null, model_attempt_budget_ms=attemptLimitMs,
                            next_candidate_reserved_ms=reservedMs }, diagnosticOperation);
                        requestStarted = true;
                        NotifyRequestState(true, requestStateChanged);
                        admitted?.Invoke(credential);
                    }
                    bool switchProvider;
                    bool invalidResponse = false;
                    try
                    {
                        if(send!=null)BeforeSend();
                        received = await (prepared.Request != null
                            ? prepared.Client.SendPreparedImageAsync(prepared.Request, attemptDeadline.Token, diagnosticOperation, BeforeSend, fastJapaneseAreas)
                            : send != null ? send(credential, image, attemptDeadline.Token, requestPrompt)
                            : SendAsync(credential, image, attemptDeadline.Token, requestPrompt, automatic, diagnosticOperation, outputTokenLimit,BeforeSend,preserveImageResolution,
                                automatic && validateResponse != null, fastJapaneseAreas,preserveOriginalRgb)).ConfigureAwait(false)
                            ?? Failure("服務沒有傳回結果");
                        // 先檢查 caller，取消同時發生時不記成模型失敗；已回傳的用量仍保留為已知資料。
                        token.ThrowIfCancellationRequested();
                        deadline.Token.ThrowIfCancellationRequested();
                        attemptDeadline.Token.ThrowIfCancellationRequested();
                        last = received;
                        // 2026-10-03 Steve Peng：選單回了 200 但 JSON 無效時，原本會結束 fallback；現在先用既有解析器驗證再決定是否切換。
                        if (last.HttpStatus == 200 && string.IsNullOrWhiteSpace(last.Error) && validateResponse != null)
                            try { validateResponse(last.Text); }
                            catch (FormatException ex) { last.Error = ex.Message; invalidResponse = true;
                                DiagnosticLog.Write("llm.response_rejected", new { reason = "layout_format_invalid", exception_type = ex.GetType().Name }, diagnosticOperation); }
                        switchProvider = invalidResponse || !(last.HttpStatus == 200 && string.IsNullOrWhiteSpace(last.Error))
                            && LlmErrorPolicy.ShouldSwitchProvider(last);
                        // 2026-11-03 Steve Peng：監看原將輸入格式／大小錯誤原封不動送遍備援。
                        // 同一 payload 的硬錯誤先交回補正；僅限制監看，快捷單次翻譯與資格／逾時策略保持。
                        if (automatic && InvalidImagePayload(last))
                        {
                            switchProvider = false;
                            DiagnosticLog.Write("llm.payload_rejected", new { http_status = last.HttpStatus,
                                reason = "input_requires_correction", fallback = false }, diagnosticOperation);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && !deadline.IsCancellationRequested && modelCancellation.IsCancellationRequested)
                    {
                        token.ThrowIfCancellationRequested();
                        deadline.Token.ThrowIfCancellationRequested();
                        if (attempt == attemptBeforeSend)
                        {
                            DiagnosticLog.Write("translation.not_sent", new { reason = "model_preparation_timeout" }, diagnosticOperation);
                            if (automatic) throw new TranslationDeferredException(1, false, "圖片準備超過本次期限；尚未送出圖片。", now().AddSeconds(1));
                            continue;
                        }
                        last = Failure("模型等待已逾時；雲端服務是否停止處理與計費無法確認。");
                        last.Usage = received?.Usage;
                        last.RetryAfterSeconds = received?.RetryAfterSeconds;
                        switchProvider = true;
                        DiagnosticLog.Write("llm.model_timeout", new { attempt, provider = credential.Provider.ToString(), model = credential.Model,
                            model_attempt_budget_ms = attemptLimitMs, next_candidate_available = hasNextCandidate,
                            late_response_received = received != null }, diagnosticOperation);
                        WriteLog(Redact("[模型逾時] " + credential.DisplayName + " / " + credential.Model +
                            (hasNextCandidate ? "：本次等待已結束，準備切換下一個模型。" : "：沒有下一個可用模型。"), secrets));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (TranslationDeferredException) { throw; }
                    catch (Exception ex)
                    {
                        token.ThrowIfCancellationRequested();
                        deadline.Token.ThrowIfCancellationRequested();
                        DiagnosticLog.Write("llm.exception", new { exception_type = ex.GetType().Name }, diagnosticOperation);
                        last = Failure(ex.Message);
                        switchProvider = LlmErrorPolicy.IsRetryableNetworkError(ex);
                    }
                    finally { if (requestStarted) NotifyRequestState(false, requestStateChanged); }
                    last.ProviderName = Redact(last.ProviderName ?? credential.DisplayName, secrets);
                    last.ModelName = Redact(last.ModelName ?? credential.Model, secrets);
                    last.Error = Redact(last.Error, secrets);
                    last.Text = Redact(last.Text, secrets);
                    token.ThrowIfCancellationRequested();
                    deadline.Token.ThrowIfCancellationRequested();
                    DiagnosticLog.Write("llm.result", new { attempt, provider = credential.Provider.ToString(), model = credential.Model,
                        http_status = last.HttpStatus, success = last.HttpStatus == 200 && string.IsNullOrWhiteSpace(last.Error) && !string.IsNullOrWhiteSpace(last.Text),
                        error_present = !string.IsNullOrWhiteSpace(last.Error), empty_response = string.IsNullOrWhiteSpace(last.Text),
                        elapsed_ms = attemptTimer.ElapsedMilliseconds, retry_after_seconds = last.RetryAfterSeconds, daily_quota_exceeded = last.IsDailyQuotaExceeded,
                        prompt_tokens = last.Usage?.PromptTokenCount, output_tokens = last.Usage?.CandidatesTokenCount, total_tokens = last.Usage?.TotalTokenCount }, diagnosticOperation);
                    WriteLog(Redact($"[結果] {credential.DisplayName} / {credential.Model}：HTTP {last.HttpStatus}" +
                        (string.IsNullOrWhiteSpace(last.Error) ? "" : "；" + last.Error), secrets));
                    token.ThrowIfCancellationRequested();
                    deadline.Token.ThrowIfCancellationRequested();
                    if (requestStarted)
                    {
                        UpdateAutomaticState(credential, last);
                        try { AttemptCompleted?.Invoke(credential, last); }
                        catch (Exception ex) { DiagnosticLog.Write("usage.callback_failed", new { exception_type = ex.GetType().Name }, diagnosticOperation); WriteLog("[記帳] 本次結果無法寫入用量紀錄。"); }
                    }
                    deadline.Token.ThrowIfCancellationRequested();
                    // 2026-10-23 Steve Peng：自動 JSON 無效時，同模型最多重送一次；網路／逾時錯誤仍走既有 fallback。
                    if (invalidResponse && automatic && !formatRetryUsed &&
                        Remaining() >= minUsefulAttemptBudgetMs * (hasNextCandidate ? 2.0 : 1.0))
                    {
                        formatRetryUsed = true;
                        // 2026-10-25 Steve Peng：Ollama 自動會重建 marker 後的格式，原尾端重試提示因此丟失。
                        // 修正資訊移至前綴且不另指定 rows／columns；一次重試、模型順序與六秒上限不變。
                        pendingPrompt = "上一次回覆未符合本次 JSON 欄位及排列契約。請重新辨讀同一張圖片，遵守本次入口指定的輸出格式，只回傳完整 JSON，不要 Markdown 或說明。\n" + prompt;
                        credentialIndex--;
                        DiagnosticLog.Write("llm.format_retry", new { provider = credential.Provider.ToString(), model = credential.Model,
                            remaining_budget_ms = Remaining(), next_candidate_available = hasNextCandidate }, diagnosticOperation);
                        continue;
                    }
                    if (!switchProvider) return CompleteRound(last);
                    DiagnosticLog.Write("llm.fallback", new { attempt, http_status = last.HttpStatus }, diagnosticOperation);
                }
                if (last != null) return CompleteRound(last);
                if (automatic) { DiagnosticLog.Write("translation.not_sent", new { reason = "all_providers_blocked_or_cooling_down" }, diagnosticOperation); throw Deferred(usable); }
                return Failure("所有已設定模型/API KEY皆無法使用");
            }
            // 2026-10-20 Steve Peng：原本已送出模型逾時後的不足額預算，仍被當成未送出而反覆延後。
            // 只將已送出且剩餘時間不足的請求交回既有失敗處理；尚未送出或真正限速仍沿用延後。
            catch (TranslationDeferredException) when (automatic && attempt > 0 && Remaining() < minUsefulAttemptBudgetMs)
            {
                token.ThrowIfCancellationRequested();
                DiagnosticLog.Write("translation.budget_exhausted", new { attempt, remaining_ms = Remaining() }, diagnosticOperation);
                return CompleteRound(last ?? Failure("自動翻譯等待時間不足；本次已送出的模型未成功。"));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                // 2026-10-05 Steve Peng：原本未送出的排隊也記成 LLM 失敗；現在沿用延後處理，不消耗失敗重試。
                if (attempt == 0)
                {
                    DiagnosticLog.Write("translation.not_sent", new { reason = "queue_deferred", elapsed_ms = requestTimer.ElapsedMilliseconds }, diagnosticOperation);
                    throw new TranslationDeferredException(1, false, "等待限速或前一筆請求完成；尚未送出圖片。",now().AddSeconds(1));
                }
                DiagnosticLog.Write("llm.timeout", new { elapsed_ms = requestTimer.ElapsedMilliseconds, attempt, provider = current?.Provider.ToString() }, diagnosticOperation);
                WriteLog(Redact("[逾時] " + current?.DisplayName + " / " + current?.Model + "：自動翻譯等待時間已用完。", secrets));
                var timeout = Failure("自動翻譯已逾時；雲端服務是否停止處理與計費無法確認。");
                timeout.ProviderName = Redact(current?.DisplayName, secrets);
                timeout.ModelName = Redact(current?.Model, secrets);
                timeout.RetryAfterSeconds = received?.RetryAfterSeconds;
                timeout.Usage = received?.Usage;
                return CompleteRound(timeout);
            }
            // 2026-10-04 Steve Peng：原本取消沒有結果紀錄，難以區分畫面變更、逾時與 HTTP 429。
            // 保留原取消行為；只記錄已遮蔽憑證的中止原因，不把取消當作供應商失敗或執行 fallback。
            catch (OperationCanceledException)
            {
                DiagnosticLog.Write("llm.cancelled", new { caller_cancelled = token.IsCancellationRequested, attempt, elapsed_ms = requestTimer.ElapsedMilliseconds }, diagnosticOperation);
                WriteLog(Redact((token.IsCancellationRequested ? "[取消] " : "[中止] ") + current?.DisplayName + " / " + current?.Model +
                    (token.IsCancellationRequested ? "：畫面已變更或監看已停止。" : "：服務請求已中止。"), secrets));
                throw;
            }
            finally { if (entered) gate.Release(); DiagnosticLog.Write("translation.request_end", new { attempt, elapsed_ms = requestTimer.ElapsedMilliseconds }, diagnosticOperation); }
        }

        // 2026-10-15 Steve Peng：原提示無法區分排隊與真正送出；只在 HTTP 送出至回覆／失敗／取消期間通知。
        // 通知失敗不影響翻譯、用量或 gate；呼叫端負責切回 UI thread。
        // 2026-10-19 Steve Peng：共用圈圈曾讀到另一筆排隊請求的位置；優先使用本請求通知，未提供時保留既有 property 契約。
        private void NotifyRequestState(bool busy, Action<bool> requestStateChanged)
        {
            try { (requestStateChanged ?? RequestStateChanged)?.Invoke(busy); }
            catch (Exception ex) { DiagnosticLog.Write("llm.activity_callback_failed", new { exception_type = ex.GetType().Name }); }
        }

        private OpenAiCompatibleClient OpenAiClient(LlmCredential credential) => openAiHttp != null && credential.Provider == LlmProvider.OpenAI
            ? new OpenAiCompatibleClient(credential.BaseUrl, credential.ApiKey, credential.Model, credential.DisplayName, openAiHttp)
            : new OpenAiCompatibleClient(credential.BaseUrl, credential.ApiKey, credential.Model, credential.DisplayName);

        private Task<GeminiResult> SendAsync(LlmCredential credential, Bitmap image, CancellationToken token, string prompt, bool automatic, string diagnosticOperation, int? outputTokenLimit,Action beforeSend,bool preserveImageResolution,bool requestJson,
            IReadOnlyList<RectangleF> fastJapaneseAreas,bool preserveOriginalRgb)
        {
            // 2026-12-07 Steve Peng：外部遊戲完整面板由呼叫者明確保留原彩圖；分析遮罩不改送圖。
            // 新參數預設false，普通文章快捷與歷史監看保留原灰階行為，不改模型及提示。
            if (credential.Provider == LlmProvider.Gemini)
                // 2026-10-21 Steve Peng：快速框選指定保留圖片尺寸；只改 Gemini 的解析度設定，不重採樣輸入圖。
                return new GeminiClient(credential.ApiKey, credential.Model).SendImageForOCRAndTranslateEx(image, token, prompt, preserveResolution: automatic || preserveImageResolution, optimizeImage: automatic, imageLog: WriteLog, diagnosticOperation: diagnosticOperation, outputTokenLimit: outputTokenLimit,beforeSend:beforeSend,requestJson:requestJson,preserveOriginalRgb:preserveOriginalRgb);
            // 2026-10-05 Steve Peng：只增加原生 Cloud adapter 分流；排隊、預算、fallback 與 prompt 保持共用。
            if (credential.Provider == LlmProvider.OllamaCloud)
                return new OllamaCloudClient(credential.ApiKey, credential.Model)
                    .SendImageForOCRAndTranslateEx(image, token, prompt, optimizeImage: automatic, imageLog: WriteLog, diagnosticOperation: diagnosticOperation, outputTokenLimit: outputTokenLimit,beforeSend:beforeSend,preserveImageResolution:preserveImageResolution,requestJson:requestJson,preserveOriginalRgb:preserveOriginalRgb);
            var client = OpenAiClient(credential);
            return client.SendImageForOCRAndTranslateEx(image, token, prompt, optimizeImage: automatic, imageLog: WriteLog,
                diagnosticOperation: diagnosticOperation, outputTokenLimit: outputTokenLimit,beforeSend:beforeSend,
                requestJson:requestJson,preserveOriginalRgb:preserveOriginalRgb,fastJapaneseAreas:fastJapaneseAreas);
        }

        // 2026-10-05 Steve Peng：原本同時編碼 PNG/JPEG 再比較；現在只產生 PNG，省去無用的 JPEG 編碼。
        // 2026-10-23 Steve Peng：原自動送圖會二值化、Ollama 可縮小、手動送圖保留彩色；灰字測試顯示這些處理會漏字，改為所有路徑只送原尺寸灰階。
        // optimize 保留既有呼叫介面，不再改變圖片；輸入不修改，輸出為 256 階 PNG。
        internal static (byte[] Bytes, string MimeType) EncodeForUpload(Bitmap image, bool optimize, Action<string> log = null, string diagnosticOperation = null,
            bool preserveOriginalRgb = false)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            // 2026-12-09 Steve Peng：近期RGB例外違反使用者重新確認的wire契約；統一重用原尺寸灰階。
            // preserveOriginalRgb保留既有ABI，但不再改變API輸出；輸入彩圖不修改，分析與歷史仍持有原圖。
            using var grayscale = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(grayscale))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.DrawImageUnscaled(image, 0, 0);
            }
            var bounds = new Rectangle(Point.Empty, grayscale.Size);
            var pixels = grayscale.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int rowLength = Math.Abs(pixels.Stride);
                var row = new byte[rowLength];
                for (int y = 0; y < grayscale.Height; y++)
                {
                    IntPtr rowAddress = IntPtr.Add(pixels.Scan0, y * pixels.Stride);
                    Marshal.Copy(rowAddress, row, 0, rowLength);
                    for (int x = 0; x < grayscale.Width; x++)
                    {
                        int offset = x * 4;
                        byte gray = (byte)((77 * row[offset + 2] + 150 * row[offset + 1] + 29 * row[offset] + 128) >> 8);
                        row[offset] = row[offset + 1] = row[offset + 2] = gray;
                    }
                    Marshal.Copy(row, 0, rowAddress, rowLength);
                }
            }
            finally { grayscale.UnlockBits(pixels); }
            using var png = new MemoryStream();
            grayscale.Save(png, ImageFormat.Png);
            var encoded = (png.ToArray(), "image/png");
            MonitorPayloadPreview.Value?.Invoke(encoded.Item1);
            DiagnosticLog.Write("image.encoded", new { width = grayscale.Width, height = grayscale.Height,
                source_width = image.Width, source_height = image.Height, grayscale = true, binary = false, resized = false,
                mode = optimize ? "automatic" : "manual", mime = encoded.Item2, bytes = encoded.Item1.Length,
                base64_characters = (encoded.Item1.Length + 2L) / 3 * 4, elapsed_ms = timer.Elapsed.TotalMilliseconds }, diagnosticOperation);
            try { log?.Invoke($"[送圖] {grayscale.Width} x {grayscale.Height}，原尺寸灰階 PNG，{encoded.Item1.Length} bytes，Base64 {(encoded.Item1.Length + 2L) / 3 * 4} 字元；處理 {timer.ElapsedMilliseconds} ms"); } catch { }
            return encoded;
        }

        private static (LlmProvider, string, string, string) Identity(LlmCredential credential)
            => (credential.Provider, credential.Model, credential.ApiKey, credential.BaseUrl);

        private bool Eligible(LlmCredential credential, DateTimeOffset timestamp)
        {
            lock (stateLock)
                return !blocked.Contains(Identity(credential))
                    && (!cooldowns.TryGetValue(Identity(credential), out var until) || until <= timestamp);
        }

        private void UpdateAutomaticState(LlmCredential credential, GeminiResult result)
        {
            lock (stateLock)
            {
                var identity = Identity(credential);
                if (result.HttpStatus == 401 || result.HttpStatus == 403) blocked.Add(identity);
                if (result.HttpStatus == 429)
                {
                    int seconds = result.RetryAfterSeconds.HasValue && result.RetryAfterSeconds.Value > 0 ? result.RetryAfterSeconds.Value : 30;
                    var until = now().AddSeconds(seconds);
                    if (!cooldowns.TryGetValue(identity, out var previous) || until > previous) cooldowns[identity] = until;
                }
            }
        }

        private TranslationDeferredException Deferred(IEnumerable<LlmCredential> credentials)
        {
            lock (stateLock)
            {
                double seconds = double.PositiveInfinity;
                var timestamp = now();
                foreach (var credential in credentials)
                {
                    var identity = Identity(credential);
                    if (blocked.Contains(identity)) continue;
                    if (cooldowns.TryGetValue(identity, out var until)) seconds = Math.Min(seconds, Math.Max(0, (until - timestamp).TotalSeconds));
                    else seconds = 0;
                }
                return new TranslationDeferredException(double.IsPositiveInfinity(seconds) ? 0 : seconds, double.IsPositiveInfinity(seconds),
                    notBefore:double.IsPositiveInfinity(seconds)?null:timestamp.AddSeconds(seconds));
            }
        }

        private async Task WaitForRateAsync(int minIntervalMs, int requestsPerMinute, CancellationToken token, Action<string> progress,
            string diagnosticOperation, Func<double> remainingBudgetMs)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var timestamp = now();
                PruneAttempts(timestamp);
                var next = lastAttempt?.AddMilliseconds(minIntervalMs) ?? timestamp;
                if (attempts.Count >= requestsPerMinute)
                {
                    var minute = attempts.ElementAt(attempts.Count - requestsPerMinute).AddMinutes(1);
                    if (minute > next) next = minute;
                }
                EnsureAdmission(remainingBudgetMs(),next>timestamp?next-timestamp:TimeSpan.Zero,next,diagnosticOperation,"rate_admission");
                if (next <= timestamp) return;
                DiagnosticLog.Write("llm.rate_wait", new { wait_ms = (next - timestamp).TotalMilliseconds, min_interval_ms = minIntervalMs,
                    requests_per_minute = requestsPerMinute }, diagnosticOperation);
                string status = "等待限速（" + Math.Ceiling((next - timestamp).TotalSeconds) + " 秒）；尚未送出圖片。";
                progress?.Invoke(status);
                // 2026-10-05 Steve Peng：已知限速等待不能在送圖前耗尽期限；延後到原限速時間，不扣回已送出的 RPM。
                await delay(next - timestamp, token).ConfigureAwait(false);
            }
        }

        private void EnsureAdmission(double remainingMs,TimeSpan wait,DateTimeOffset next,string operation,string phase)
        {
            if(remainingMs-wait.TotalMilliseconds>=minUsefulAttemptBudgetMs)return;
            var notBefore=next>now()?next:now().AddSeconds(1);
            DiagnosticLog.Write("translation.not_sent",new{reason="rate_deferred",phase,remaining_budget_ms=remainingMs,
                wait_ms=wait.TotalMilliseconds,min_useful_attempt_budget_ms=minUsefulAttemptBudgetMs,not_before=notBefore},operation);
            throw new TranslationDeferredException((notBefore-now()).TotalSeconds,false,"等待限速或准入期限不足；尚未送出本次圖片。",notBefore);
        }

        private void RecordAttempt()
        {
            var timestamp = now();
            PruneAttempts(timestamp);
            // 僅需最近 1000 筆，與可設定 RPM 上限一致；手動大量請求也不增加無界紀錄。
            if (attempts.Count == 1000) attempts.Dequeue();
            attempts.Enqueue(timestamp);
            lastAttempt = timestamp;
        }

        private void PruneAttempts(DateTimeOffset timestamp)
        {
            while (attempts.Count > 0 && attempts.Peek() <= timestamp.AddMinutes(-1)) attempts.Dequeue();
        }

        private static GeminiResult Failure(string message) => new GeminiResult { HttpStatus = 0, Error = message, Text = "錯誤：" + message };

        // 功能：辨識 Provider 明確回報的圖片輸入硬錯誤；不以模糊的 400 或資格錯誤猜測 payload 無效。
        // 輸入是該次服務回覆，輸出只控制監看的同圖備援；不讀取或改寫圖片及憑證。
        private static bool InvalidImagePayload(GeminiResult result)
        {
            if (result.HttpStatus is 413 or 415 or 422) return true;
            if (result.HttpStatus != 400) return false;
            string text = (result.Error ?? "") + " " + (result.Text ?? "");
            return System.Text.RegularExpressions.Regex.IsMatch(text,
                "invalid[_ ](?:image|format|payload)|unsupported[_ ](?:image|format|media)|" +
                "(?:image|payload|request body|request size).{0,80}(?:too (?:large|big|long)|exceed|invalid|cannot decode|unsupported)|" +
                "(?:context[_ ]length|token count|max_tokens|max_output_tokens).{0,80}(?:exceed|maximum|too (?:large|long))|" +
                "maximum context length|context_length_exceeded|request_too_large",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static string Redact(string text, IEnumerable<string> secrets)
        {
            if (text == null) return null;
            foreach (var secret in secrets) text = text.Replace(secret, "[redacted]").Replace(Uri.EscapeDataString(secret), "[redacted]");
            return text;
        }

        private void WriteLog(string message)
        {
            try { Log?.Invoke(message); } catch { }
        }
    }
}
