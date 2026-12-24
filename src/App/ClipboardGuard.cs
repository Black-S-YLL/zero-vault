using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace KeyCoffer.App
{
    /// <summary>
    /// 受控剪贴板。所有公开方法必须在 UI（STA）线程调用，因此天然串行；
    /// 额外用 generation 代次保证：并发复制、锁定取消、定时器触发都不会清掉
    /// 「不是本次写入」的剪贴板内容。
    /// 行为对齐 Electron 版 src/core/clipboard-guard.js：
    ///   - 写入后 clearAfterSeconds 秒检查；仅当剪贴板文本（CRLF/CR 归一化后）仍等于本次写入内容才清空；
    ///   - 新的复制或取消会立即作废旧代次，并仅在旧内容仍匹配时清空旧内容。
    /// </summary>
    internal sealed class ClipboardGuard : IDisposable
    {
        private enum MatchResult { Cleared, NotMatching, Unavailable }

        private readonly Timer _timer;
        private string _expected;     // 归一化后的本次写入内容；null 表示无待清理内容
        private long _generation;
        private bool _disposed;

        public ClipboardGuard()
        {
            _timer = new Timer();
            _timer.Interval = 1000;
            _timer.Tick += OnTimerTick;
        }

        public static string Normalize(string text)
        {
            if (text == null) return null;
            return text.Replace("\r\n", "\n").Replace("\r", "\n");
        }

        /// <summary>写入剪贴板并安排定时清理。写入失败抛异常（由调用方转为 INTERNAL_ERROR）。</summary>
        public void CopySecretWithAutoClear(string text, int clearAfterSeconds)
        {
            if (_disposed) throw new ObjectDisposedException("ClipboardGuard");
            Cancel();                      // 作废旧代次，并在旧内容仍匹配时清掉旧内容
            _generation++;
            long myGeneration = _generation;
            _expected = Normalize(text);
            try
            {
                // copy=true：让剪贴板数据在本进程退出后仍可用（直到被覆盖或到期清理）。
                Clipboard.SetDataObject(text, true);
            }
            catch (Exception)
            {
                if (myGeneration == _generation) _expected = null;
                throw;
            }
            if (myGeneration != _generation)
            {
                // 理论上不会发生（UI 线程串行），保守起见不启动计时器。
                return;
            }
            _timer.Stop();
            _timer.Interval = Math.Max(1000, clearAfterSeconds * 1000);
            _timer.Start();
        }

        /// <summary>取消待清理任务；若当前剪贴板仍是本守卫写入的内容则立即清空。锁定/退出时调用。</summary>
        public void Cancel()
        {
            string stale = _expected;
            _generation++;
            try { _timer.Stop(); } catch { }
            _expected = null;
            if (stale != null) ClearIfMatches(stale);
        }

        private void OnTimerTick(object sender, EventArgs e)
        {
            try { _timer.Stop(); } catch { }
            if (_disposed) return;
            string stale = _expected;
            if (stale == null) return;
            long myGeneration = _generation;
            MatchResult result = ClearIfMatches(stale);
            if (result == MatchResult.Unavailable)
            {
                // 剪贴板暂时被其它进程占用：稍后重试，代次没变才继续盯着同一份内容。
                if (myGeneration == _generation && !_disposed)
                {
                    _timer.Interval = 1500;
                    _timer.Start();
                }
                return;
            }
            if (result == MatchResult.Cleared && myGeneration == _generation)
            {
                _expected = null;
            }
        }

        private static MatchResult ClearIfMatches(string expectedNormalized)
        {
            string current;
            try
            {
                if (!Clipboard.ContainsText()) return MatchResult.NotMatching;
                current = Clipboard.GetText();
            }
            catch
            {
                // 剪贴板被其它进程占用等：与 Electron 版一致不抛错。
                return MatchResult.Unavailable;
            }
            if (Normalize(current) != expectedNormalized) return MatchResult.NotMatching;
            try
            {
                Clipboard.Clear();
                return MatchResult.Cleared;
            }
            catch (ExternalException)
            {
                return MatchResult.Unavailable;
            }
            catch
            {
                return MatchResult.Unavailable;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _timer.Stop(); } catch { }
            try { _timer.Dispose(); } catch { }
        }
    }
}
