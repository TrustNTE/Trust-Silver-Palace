using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TrustSP.Helpers;
// 显性别名：GlobalUsings.cs 全局引入了 System.Windows.Forms / System.Drawing，
// 裸写 Brush / KeyEventArgs 会撞名（CS0104）。
// 剪贴板统一走 ClipboardHelper（Win32），不再需要 System.Windows.Clipboard 别名。
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace TrustSP.Views.Controls
{
    // 追加 Trace = 4、Capture = 5（必须追加在末尾，不能插队——枚举值即过滤优先级）
    public enum LogEntryLevel { Debug = 0, Info = 1, Warn = 2, Error = 3, Trace = 4, Capture = 5 }

    public sealed class LogEntry
    {
        public string Text { get; }
        public LogEntryLevel Level { get; }
        public Brush Brush { get; }
        public LogEntry(string text, LogEntryLevel level, Brush brush)
        {
            Text = text;
            Level = level;
            Brush = brush;
        }
    }

    public partial class LogConsoleControl : UserControl
    {
        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            nameof(Title), typeof(string), typeof(LogConsoleControl), new PropertyMetadata("运行日志", OnTitleChanged));

        public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

        private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is LogConsoleControl c) c.TitleText.Text = e.NewValue as string;
        }

        private readonly ObservableCollection<LogEntry> _entries = new();
        private readonly ICollectionView _view;
        private readonly List<LogEntry> _pending = new();
        private readonly object _gate = new();
        private DispatcherTimer? _flushTimer;
        private ScrollViewer? _listScrollViewer;
        private bool _atBottom = true;

        /// <summary>缓冲上限（条）。虚拟化下 2000 条无压力。</summary>
        public int MaxVisibleLines { get; set; } = 2000;

        /// <summary>显示过滤下限。仅影响显示，不影响生成与复制。</summary>
        public LogEntryLevel MinLevel { get; set; } = LogEntryLevel.Debug;

        /// <summary> DEBUG专用chip：true 时忽略 MinLevel，仅显示 Debug 级条目。</summary>
        public bool DebugOnly { get; private set; }

        /// <summary> TRACE专用chip：true 时忽略 MinLevel，仅显示 Trace 级条目。</summary>
        public bool TraceOnly { get; private set; }

        /// <summary>截图专用chip：true 时忽略 MinLevel，仅显示 Capture 级（截图引擎/抓帧心跳/截图失败）条目。</summary>
        public bool CaptureOnly { get; private set; }

        /// <summary>
        /// 遮罩专用的「允许级别集合」过滤。非 null 时 Matches 改走纯并集语义（只显示集合内的级别），
        /// 与日志窗口的 MinLevel/DebugOnly/TraceOnly 三套单选逻辑完全隔离——本控件日志窗口实例不调用此方法，字段保持 null 不受影响。
        /// </summary>
        private HashSet<LogEntryLevel>? _maskAllowedLevels;

        public LogConsoleControl()
        {
            InitializeComponent();
            _view = CollectionViewSource.GetDefaultView(_entries);
            _view.Filter = o => o is LogEntry e && Matches(e);
            LogList.ItemsSource = _view;
            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _flushTimer.Tick += (_, _) => FlushLogs();
            this.Loaded += (_, _) => { _flushTimer?.Start(); EnsureScrollViewerTracked(); };
            this.Unloaded += (_, _) => _flushTimer?.Stop();
        }

        public void EnqueueLine(string line)
        {
            lock (_gate)
            {
                _pending.Add(Parse(line));
                if (_pending.Count > 500) _pending.RemoveAt(0);
            }
        }

        public void Clear()
        {
            lock (_gate) _pending.Clear();
            _entries.Clear();
        }

        private static LogEntry Parse(string line) => new(line, DetectLevel(line), LogPalette.Pick(line));

        private static LogEntryLevel DetectLevel(string line)
        {
            // 实锤格式："[16:39:18.003] [INFO] 正文"
            int first = line.IndexOf(']');
            if (first <= 0 || first + 2 >= line.Length || line[first + 1] != ' ' || line[first + 2] != '[')
                return LogEntryLevel.Info;
            int end = line.IndexOf(']', first + 2);
            if (end < 0) return LogEntryLevel.Info;
            var tag = line.Substring(first + 3, end - first - 3);
            if (tag.Equals("DEBUG", StringComparison.OrdinalIgnoreCase)) return LogEntryLevel.Debug;
            if (tag.Equals("WARN", StringComparison.OrdinalIgnoreCase)) return LogEntryLevel.Warn;
            if (tag.Equals("ERROR", StringComparison.OrdinalIgnoreCase)) return LogEntryLevel.Error;
            if (tag.Equals("TRACE", StringComparison.OrdinalIgnoreCase)) return LogEntryLevel.Trace;
            if (tag.Equals("CAPTURE", StringComparison.OrdinalIgnoreCase)) return LogEntryLevel.Capture;
            return LogEntryLevel.Info;
        }

        private void FlushLogs()
        {
            LogEntry[] batch;
            lock (_gate)
            {
                if (_pending.Count == 0) return;
                batch = _pending.ToArray();
                _pending.Clear();
            }
            foreach (var entry in batch)
            {
                // 遮罩模式（_maskAllowedLevels != null）先按勾选级别过滤再入缓冲：
                // 旧逻辑把 DEBUG/TRACE 也塞进 _entries，再用 MaxVisibleLines（遮罩只有 10 行）裁掉最旧的，
                // 结果被过滤掉的刷屏日志照样把真正显示的 INFO 挤出缓冲——表现就是游戏遮罩日志几秒钟被刷没。
                // 日志窗口实例不设置 _maskAllowedLevels，行为保持原样（仍保留全量历史供切换级别查看）。
                if (_maskAllowedLevels != null && !_maskAllowedLevels.Contains(entry.Level)) continue;
                _entries.Add(entry);
            }
            while (_entries.Count > MaxVisibleLines) _entries.RemoveAt(0);
            if (_atBottom && _entries.Count > 0) LogList.ScrollIntoView(_entries[^1]);
        }

        private void EnsureScrollViewerTracked()
        {
            if (_listScrollViewer != null) return;
            _listScrollViewer = FindScrollViewer(LogList);
            if (_listScrollViewer != null)
                _listScrollViewer.ScrollChanged += (_, e) =>
                {
                    if (e.ExtentHeightChange == 0)
                        _atBottom = _listScrollViewer.VerticalOffset + _listScrollViewer.ViewportHeight >= _listScrollViewer.ExtentHeight - 24;
                };
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer sv) return sv;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var r = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (r != null) return r;
            }
            return null;
        }

        /// <summary>切换显示过滤（级别 chips 调用）。debugOnly/traceOnly/captureOnly=true 时只看对应级别。</summary>
        public void ApplyMinLevel(LogEntryLevel level, bool debugOnly = false, bool traceOnly = false, bool captureOnly = false)
        {
            MinLevel = level;
            DebugOnly = debugOnly;
            TraceOnly = traceOnly;
            CaptureOnly = captureOnly;
            _view.Refresh();
        }

        /// <summary>
        /// 遮罩专用：设置允许显示的级别集合（纯并集，勾哪些显示哪些）。传 null 恢复为日志窗口的 MinLevel 逻辑。
        /// </summary>
        public void SetMaskAllowedLevels(IEnumerable<LogEntryLevel>? levels)
        {
            _maskAllowedLevels = levels is null ? null : new HashSet<LogEntryLevel>(levels);
            _view.Refresh();
        }

        /// <summary> 统一过滤判定：DebugOnly/TraceOnly/CaptureOnly 只看对应级别；TRACE、CAPTURE 行仅在「全部」跟随显示。</summary>
        private bool Matches(LogEntry e)
        {
            // 遮罩模式优先：纯并集，只显示勾选的级别（含 TRACE，不再受"全部才显示"约束）
            if (_maskAllowedLevels != null) return _maskAllowedLevels.Contains(e.Level);
            if (DebugOnly) return e.Level == LogEntryLevel.Debug;
            if (TraceOnly) return e.Level == LogEntryLevel.Trace;
            if (CaptureOnly) return e.Level == LogEntryLevel.Capture;
            // TRACE / CAPTURE 是正交通道：只在「全部」(MinLevel=Debug) 跟随显示，INFO/WARN/ERROR chip 不夹带
            if (e.Level == LogEntryLevel.Trace || e.Level == LogEntryLevel.Capture) return MinLevel == LogEntryLevel.Debug;
            return e.Level >= MinLevel;
        }

        private void CopySelected_Click(object sender, RoutedEventArgs e) => CopySelected();
        private void SelectAll_Click(object sender, RoutedEventArgs e) => LogList.SelectAll();

        private void LogList_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && LogList.SelectedItems.Count > 0)
            {
                CopySelected();
                e.Handled = true;
            }
        }

        public void CopySelected()
        {
            if (LogList.SelectedItems.Count == 0) return;
            var sb = new System.Text.StringBuilder();
            foreach (var item in LogList.SelectedItems)
                if (item is LogEntry le) sb.AppendLine(le.Text);
            // 走 Win32 版：内部已重试且全程吞异常，不会把 CLIPBRD_E_CANT_OPEN 抛到调试器。
            ClipboardHelper.SetText(sb.ToString());
        }

        /// <summary>全选并复制整个缓冲，返回复制的行数。</summary>
        public int CopyAllBuffered()
        {
            if (_entries.Count == 0) return 0;
            LogList.SelectAll();
            int n = LogList.SelectedItems.Count;
            CopySelected();
            return n;
        }
    }
}
