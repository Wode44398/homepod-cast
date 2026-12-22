using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace HomePodCast.App.ViewModels;

/// <summary>
/// 手写的极简 MVVM 基类。
///
/// 没引 CommunityToolkit.Mvvm 是因为它要在 csproj 里加 PackageReference，
/// 而本工程 csproj 由集成方统一维护（见交付说明）。真要引包的话
/// 这两个类型可以直接删掉、把 <c>ObservableObject</c> 换成 Toolkit 的同名类型，
/// 视图模型代码一行都不用改。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>返回 true 表示值真的变了。相等就不发通知 —— 60fps 场景下这一步能省掉大量无效布局。</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>同步命令。</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute()) { }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);

    /// <summary>
    /// 手动通知。没有挂 CommandManager.RequerySuggested 是有意的：
    /// 那个事件在每次输入/焦点变化时都会重新问一遍所有命令，
    /// 电平表 60fps 跑着的时候这是白白的 CPU。谁改了状态谁负责调这个。
    /// </summary>
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>异步命令。执行期间自动禁用自己，避免用户连点造成并发的 CONNECT/TEARDOWN。</summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private bool _running;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute()) { }

    public AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        RaiseCanExecuteChanged();
        try { await _execute(parameter).ConfigureAwait(true); }
        catch (Exception ex) { UnhandledCommandException?.Invoke(this, ex); }
        finally { _running = false; RaiseCanExecuteChanged(); }
    }

    /// <summary>
    /// <c>async void</c> 里漏出来的异常会直接杀进程。命令的实现方不该抛，
    /// 但真抛了要有地方接住并变成界面上的错误话术，而不是崩掉。
    /// </summary>
    public static event EventHandler<Exception>? UnhandledCommandException;

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
