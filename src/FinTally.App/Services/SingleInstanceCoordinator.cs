using System.IO;
using System.Threading;
using FinTally.Domain.ValueObjects;
using Serilog;

namespace FinTally.App.Services;

/// <summary>
/// 按当前用户会话与数据库路径隔离的单实例互斥锁与跨进程唤醒协调器。
/// 支持应用隐藏至系统托盘后，二次启动直接唤醒并恢复已有实例窗口。
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    private const string GlobalRunningMutexName = @"Local\FinTally_AppRunning";

    private readonly Mutex _mutex;
    private readonly Mutex? _globalRunningMutex;
    private readonly string _activateEventName;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _registeredWaitHandle;
    private bool _ownsMutex;
    private bool _ownsGlobalMutex;
    private bool _disposed;

    public bool IsPrimaryInstance => _ownsMutex;

    private SingleInstanceCoordinator(Mutex mutex, bool ownsMutex, Mutex? globalRunningMutex, bool ownsGlobalMutex, string activateEventName)
    {
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        _globalRunningMutex = globalRunningMutex;
        _ownsGlobalMutex = ownsGlobalMutex;
        _activateEventName = activateEventName;
    }

    public static SingleInstanceCoordinator Acquire(string databasePath)
    {
        string normalizedPath = Path.GetFullPath(databasePath).ToUpperInvariant();
        string dbHash = TextNormalizer.ComputeSha256Hex(normalizedPath)[..16];
        string mutexName = $@"Local\FinTally_SingleInstance_{dbHash}";
        string activateEventName = $@"Local\FinTally_Activate_{dbHash}";

        var mutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        Mutex? globalMutex = null;
        bool ownsGlobal = false;
        if (createdNew)
        {
            try
            {
                globalMutex = new Mutex(initiallyOwned: true, GlobalRunningMutexName, out ownsGlobal);
            }
            catch
            {
                // 全局安装检测互斥体创建失败不影响主实例运行
            }
        }

        return new SingleInstanceCoordinator(mutex, createdNew, globalMutex, ownsGlobal, activateEventName);
    }

    /// <summary>主实例注册激活信号监听，当后续重复启动触发事件时执行回调。</summary>
    public void StartListeningForActivation(Action onActivationRequested)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_ownsMutex)
        {
            throw new InvalidOperationException("仅主实例允许监听激活信号。");
        }

        _activateEvent?.Dispose();
        _activateEvent = new EventWaitHandle(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: _activateEventName);

        _registeredWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (state, timedOut) =>
            {
                if (timedOut || _disposed)
                {
                    return;
                }

                try
                {
                    ((Action)state!).Invoke();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "处理二次启动唤醒信号时发生异常。");
                }
            },
            onActivationRequested,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>次实例发送跨进程唤醒信号，通知已驻留运行的主实例显示主窗口。</summary>
    public bool SignalPrimaryInstanceToActivate()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_activateEventName, out EventWaitHandle? existingEvent))
            {
                using (existingEvent)
                {
                    return existingEvent.Set();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "发送单实例唤醒信号失败。");
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _registeredWaitHandle?.Unregister(null);
        }
        catch
        {
            // 忽略注销等待句柄异常
        }

        try
        {
            _activateEvent?.Dispose();
        }
        catch
        {
            // 忽略事件销毁异常
        }

        try
        {
            if (_ownsGlobalMutex && _globalRunningMutex is not null)
            {
                _globalRunningMutex.ReleaseMutex();
                _ownsGlobalMutex = false;
            }
        }
        catch
        {
            // 忽略跨线程释放异常
        }
        finally
        {
            _globalRunningMutex?.Dispose();
        }

        try
        {
            if (_ownsMutex)
            {
                _mutex.ReleaseMutex();
                _ownsMutex = false;
            }
        }
        catch
        {
            // 忽略跨线程释放异常
        }
        finally
        {
            _mutex.Dispose();
        }
    }
}
