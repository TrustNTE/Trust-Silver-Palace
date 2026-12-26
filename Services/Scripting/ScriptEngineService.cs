using Microsoft.ClearScript.V8;
using Microsoft.ClearScript;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Services;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Scripting
{
    /// <summary>脚本结束方式。用返回值替代异常传递状态，避免调试器"引发的异常"通知。</summary>
    public enum ScriptFinish { Completed, Stopped, TimedOut, Error }

    /// <summary>脚本执行结果：状态 + 输出/错误。停止与超时都不再抛异常。</summary>
    public sealed class ScriptExecResult
    {
        public ScriptFinish Finish { get; init; }
        public string Output { get; init; } = "";
        public string? Error { get; init; }
    }

    public class ScriptEngineService : IDisposable
    {
        private V8ScriptEngine? _engine;
        private readonly ILogService _logService;
        private readonly JsGameApi _jsApi;
        private readonly JsVisionApi _vision;
        private readonly string _scriptDir;

        private readonly SemaphoreSlim _executeLock = new(1, 1);
        private readonly object _engineLock = new();

        private readonly object _tokenGate = new();
        private CancellationToken _currentToken = CancellationToken.None;

        // 当前轮次的内部 CTS：StopScript 需取消它，否则面板路径（外部令牌 None / 无超时）
        // 的 WhenAny 永远等不到信号，停止按钮形同虚设。
        private CancellationTokenSource? _runCts;

        private volatile bool _stopRequested;
        private volatile bool _lastRunStopped;

        // 停止后让脚本永久冻结在 await 上的 Task：不抛异常（输出窗口零红字），
        // 也不像旧版 sleep"提前 return"那样让 while(true) 空转加速、狂按攻击/抓帧/打日志。
        // 脚本挂起后不再产生任何动作；代价是该 Task 与 V8 引擎常驻内存（几 MB，不占 CPU）。
        private static readonly Task FrozenForever = new TaskCompletionSource<object?>().Task;

        /// <summary>上一次执行是否被用户停止（供 UI 显示"已停止"；读取后清零）。</summary>
        public bool ConsumeStoppedFlag()
        {
            bool v = _lastRunStopped;
            _lastRunStopped = false;
            return v;
        }

        private CancellationToken ReadToken() { lock (_tokenGate) return _currentToken; }
        private void WriteToken(CancellationToken t) { lock (_tokenGate) _currentToken = t; }

        public event Action<string, string>? OnJsLog;

        private void RaiseJsLog(string level, string msg)
        { try { OnJsLog?.Invoke(level, msg); } catch { } }

        // 构造参数加了 huanhe —— HuanHeDetector 在 App.xaml.cs 注册后 DI 自动注入
        public ScriptEngineService(ILogService logService, IInputRouter router, IAutomationContext autoCtx,
            IGameService game, NteRenderContextManager render,
            TrustSP.Services.Triggers.HuanHeDetector huanhe)
        {
            _logService = logService;
            _jsApi = new JsGameApi(router, autoCtx, logService);
            _jsApi.DriveProvider = () => router.CurrentDrive;
            _vision = new JsVisionApi(game, autoCtx, render, huanhe);
            _scriptDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UserData", "Scripts");
            Directory.CreateDirectory(_scriptDir);
        }

        private void InitializeEngine()
        {
            _engine = new V8ScriptEngine(V8ScriptEngineFlags.EnableTaskPromiseConversion);

            _engine.AddHostObject("log", new
            {
                info = new Action<string>(msg => { _logService.LogInfo($"[JS] {msg}"); RaiseJsLog("info", msg); }),
                error = new Action<string>(msg => { _logService.LogError($"[JS] {msg}"); RaiseJsLog("error", msg); }),
                debug = new Action<string>(msg => { _logService.LogDebug($"[JS] {msg}"); RaiseJsLog("debug", msg); })
            });

            _engine.AddHostObject("file", new LimitedFile(_scriptDir));
            _engine.AddHostObject("vision", _vision);                // JS 里直接用 vision

            // sleep 返回 Task（引擎已开 EnableTaskPromiseConversion），JS 的 await sleep() 才是真等待。
            // ★停止语义：一旦检测到停止，返回一个永不完成的 Task，让脚本永久冻结在 await 上。
            //   ——旧的"提前 return"会让 while(true) 循环 0 延迟空转（狂按攻击/抓帧/打日志），
            //   这是 BossFight 停不下来的真正原因。冻结既不让脚本继续，又不抛异常（零红字）。
            _engine.AddHostObject("sleep", new Func<int, Task>(async ms =>
            {
                if (ms < 0) ms = 0;
                var token = ReadToken();
                if (token.IsCancellationRequested || _stopRequested)
                {
                    await FrozenForever;
                    return;
                }
                await Task.Delay(ms);
                // 睡眠期间若点了停止：同样冻结，不让脚本走完本轮再开始下一轮。
                if (token.IsCancellationRequested || _stopRequested)
                    await FrozenForever;
            }));

            _engine.AddHostObject("automation", _jsApi);
        }

        private static string Wrap(string code) => "(async () => {\r\n" + code + "\r\n})()";

        public bool TryCompile(string code, out string error)
        {
            try
            {
                using var e = new V8ScriptEngine();
                e.Compile(Wrap(code));
                error = "";
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>
        /// 等待脚本在检查点协作收尾。给一个短宽限期；绝不调用 Interrupt——
        /// 中断必然抛 ScriptInterruptedException（调试器输出红字）。纯 JS 死循环无法协作退出，
        /// 宽限期后直接放弃，脚本线程留在后台。这是"输出窗口零异常"的既定代价。
        /// </summary>
        private async Task SettleTaskAsync(Task task)
        {
            if (task.IsCompleted) { ObserveTask(task); return; }

            var grace = await Task.WhenAny(task, Task.Delay(300));
            if (grace == task) { ObserveTask(task); return; }

            _logService.LogWarning("[JS] 脚本未在检查点收尾，放弃等待（未强制中断，纯JS死循环将在后台继续运行）");
        }

        private static void ObserveTask(Task task)
        {
            // 访问 Exception 属性即完成观察，避免 UnobservedTaskException。
            // 不用 GetResult()——它会把异常重新抛给调试器，触发"引发的异常"通知。
            _ = task.Exception;
        }

        public async Task<ScriptExecResult> ExecuteScriptAsync(string scriptContent, int timeoutMs, CancellationToken externalToken = default,
            int iteration = 0, string? groupName = null)
        {
            await _executeLock.WaitAsync(externalToken);
            Task<object?>? executeTask = null;
            // 真正代表脚本执行的 Task：async 脚本是内层 jsTask（Evaluate 返回 Promise 后
            // executeTask 立即完成，但脚本体还在 await 上跑）；同步脚本才是 executeTask 本身。
            // finally 必须用它判断引擎能否释放，否则会对仍在运行的引擎 Dispose（native 崩溃）。
            Task? scriptTask = null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            if (timeoutMs > 0) cts.CancelAfter(timeoutMs);

            _stopRequested = false;
            _lastRunStopped = false;
            _runCts = cts;
            WriteToken(cts.Token);
            _vision.ClearCache();                                    // 模板缓存清空（改模板立即生效）
            _vision.StopRequested = () => _stopRequested || ReadToken().IsCancellationRequested;
            _jsApi.StopRequested = () => _stopRequested || ReadToken().IsCancellationRequested;

            var finish = ScriptFinish.Completed;
            string output = "";
            string? error = null;

            try
            {
                lock (_engineLock)
                {
                    InitializeEngine();
                    // env：引擎每次执行都是新建（finally 里 Dispose），按次注入无快照失效问题。
                    // 脚本内用法：env.iteration（第几次，从 1 起）、env.groupName（配置组名）
                    _engine?.AddHostObject("env", new { iteration, groupName });
                }

                var wrapped = Wrap(scriptContent);
                executeTask = Task.Run(() => (object?)_engine!.Evaluate(wrapped), cts.Token);

                var completedTask = await Task.WhenAny(executeTask, Task.Delay(Timeout.Infinite, cts.Token));

                if (completedTask != executeTask)
                {
                    // 同步脚本被停止卡住
                    scriptTask = executeTask;
                    // 停止/超时：只等检查点协作收尾，绝不强制中断（零异常优先）
                    await SettleTaskAsync(executeTask);
                    finish = (_stopRequested || externalToken.IsCancellationRequested)
                        ? ScriptFinish.Stopped : ScriptFinish.TimedOut;
                }
                else
                {
                    object? result = await executeTask;

                    if (result is Task jsTask)
                    {
                        // async 脚本：Evaluate 只返回 Promise（executeTask 已完成），
                        // 真正在跑的是 jsTask，必须记下来供 finally 判断引擎能否释放。
                        scriptTask = jsTask;
                        var asyncCompletedTask = await Task.WhenAny(jsTask, Task.Delay(Timeout.Infinite, cts.Token));
                        if (asyncCompletedTask != jsTask)
                        {
                            await SettleTaskAsync(jsTask);
                            finish = (_stopRequested || externalToken.IsCancellationRequested)
                                ? ScriptFinish.Stopped : ScriptFinish.TimedOut;
                        }
                        else
                            result = jsTask.GetType().GetProperty("Result")?.GetValue(jsTask);
                    }
                    else scriptTask = executeTask;   // 同步脚本：executeTask 即脚本本体（已完成）

                    if (finish == ScriptFinish.Completed)
                    {
                        if (_stopRequested)
                            finish = ScriptFinish.Stopped;
                        else
                            output = HandleJsResult(result);
                    }
                }
            }
            // 全部转成状态返回，不再 throw——输出窗口不会再有"引发的异常"通知。
            catch (ScriptInterruptedException) { finish = ScriptFinish.Stopped; }
            catch (OperationCanceledException)
            {
                finish = (_stopRequested || externalToken.IsCancellationRequested)
                    ? ScriptFinish.Stopped : ScriptFinish.TimedOut;
            }
            catch (ScriptEngineException ex) when (ex.InnerException is OperationCanceledException
                                                    || ex.InnerException is ScriptInterruptedException
                                                    || cts.IsCancellationRequested
                                                    || _stopRequested)
            {
                finish = (_stopRequested || externalToken.IsCancellationRequested)
                    ? ScriptFinish.Stopped : ScriptFinish.TimedOut;
            }
            catch (ScriptEngineException ex)
            {
                // 真正的 JS 语法/运行时错误：记日志，仍以状态返回，不外抛
                error = ex.Message;
                finish = ScriptFinish.Error;
                _logService.LogError($"❌ 脚本运行时异常: {ex.Message}");
            }
            catch (Exception ex)
            {
                error = ex.Message;
                finish = ScriptFinish.Error;
                _logService.LogError($"❌ 脚本运行时异常: {ex.Message}");
            }
            finally
            {
                WriteToken(CancellationToken.None);
                _jsApi.ReleaseHeldKeys();   // 停止/超时/出错都批量释放按住的键,防WASD卡键

                if (scriptTask != null && !scriptTask.IsCompleted)
                    _logService.LogWarning("[JS] 脚本仍在 await 上冻结（已停止输入动作），放弃等待");

                _runCts = null;

                // ★不在脚本仍运行时 Dispose V8 引擎：native 层有概率抛 AccessViolationException，
                //   全局 handler 拦不住。必须用 scriptTask（async 脚本的真实执行体）判断——
                //   executeTask 在 Evaluate 返回 Promise 时就完成了，不能作为脚本结束的依据。
                V8ScriptEngine? engine;
                lock (_engineLock) { engine = _engine; _engine = null; }
                if (engine != null)
                {
                    if (scriptTask == null || scriptTask.IsCompleted)
                    {
                        // 脚本已结束：立即释放
                        try { engine.Dispose(); }
                        catch (Exception ex) { _logService.LogWarning($"[JS] V8 引擎释放失败：{ex.Message}"); }
                    }
                    else
                    {
                        // 脚本冻结在永不完成的 await 上：永不 Dispose（避免 native 崩溃），
                        // 引擎交给 GC。冻结脚本不再产生任何输入动作，只是占几 MB 内存。
                        _logService.LogWarning("[JS] 脚本已冻结，V8 引擎不释放（避免崩溃），交由 GC 回收");
                        var task = scriptTask;
                        _ = task.ContinueWith(t =>
                        {
                            _ = t.Exception;   // 观察 abandoned 任务的最终异常，避免 UnobservedTaskException
                            try { engine.Dispose(); } catch { }
                        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                    }
                }

                // _lastRunStopped 需在 _stopRequested 清零前记录，供 UI 显示"已停止"
                if (_stopRequested) _lastRunStopped = true;
                _stopRequested = false;
                _executeLock.Release();
            }

            return new ScriptExecResult { Finish = finish, Output = output, Error = error };
        }

        /// <summary>
        /// 协作式停止：只置标志，不调 Interrupt。脚本在 sleep / AttackHold / vision.WaitFind
        /// 及输入 API 的检查点自行收尾，全程不抛 ScriptInterruptedException，调试器不再弹异常。
        /// </summary>
        public void StopScript()
        {
            _stopRequested = true;
            // 必须唤醒 WhenAny：面板路径传的是 CancellationToken.None 且无超时，
            // 不取消内部 CTS 的话，等待循环永远收不到停止信号。
            try { _runCts?.Cancel(); } catch { }
        }

        private string HandleJsResult(object? jsResult)
        {
            if (jsResult == null) return string.Empty;
            if (jsResult is string || jsResult is int || jsResult is bool || jsResult is double)
                return jsResult.ToString()!;
            try
            {
                var json = _engine?.Script.JSON.stringify(jsResult);
                return json?.ToString() ?? "{}";
            }
            catch { return jsResult.ToString() ?? string.Empty; }
        }

        public void Dispose()
        {
            lock (_engineLock) { _engine?.Dispose(); _engine = null; }
            _executeLock.Dispose();
        }
    }
}