using System.Collections.ObjectModel;
using System.Reactive.Concurrency;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public sealed class CommandPaletteViewModel : IDisposable
{
    private readonly ILogger<CommandPaletteViewModel> _logger = Log.CreateLogger<CommandPaletteViewModel>();
    private static readonly TimeSpan s_queryThrottle = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan s_stateChangeThrottle = TimeSpan.FromMilliseconds(50);

    private readonly CommandPaletteService _service;
    internal INotificationService Notifications { get; }
    private readonly ObservableCollection<CommandPaletteItemViewModel> _filteredCommands = [];
    private IReadOnlyList<PaletteCommand> _snapshot = [];
    private readonly IDisposable _querySubscription;
    private readonly IDisposable _activeTabSubscription;
    private CompositeDisposable _stateChangeSubscriptions = [];
    private readonly IDisposable _promptQuerySubscription;
    private CommandPaletteInteractionSession? _interaction;
    private bool _disposed;

    public CommandPaletteViewModel(CommandPaletteService service, EditorService editorService)
        : this(service, editorService, editorService.SelectedTabItem)
    {
    }

    // shownTab is the tab of the window that has the palette, as the service has it.
    public CommandPaletteViewModel(
        CommandPaletteService service, EditorService editorService, IReadOnlyReactiveProperty<EditorTabItem?> shownTab)
    {
        _service = service;
        Notifications = editorService.AppServices.GetRequiredService<INotificationService>();
        FilteredCommands = new ReadOnlyObservableCollection<CommandPaletteItemViewModel>(_filteredCommands);

        _promptQuerySubscription = Query.Subscribe(value =>
        {
            if (Prompt.Value is { } prompt)
                TryUpdatePrompt(prompt, value);
        });

        _querySubscription = Query
            .Skip(1)
            .Throttle(s_queryThrottle)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshFiltered());

        // パレット表示中にアクティブタブが切り替わったらスナップショットを取り直して
        // コマンド一覧と CanExecute 結果を最新の状態に追従させる。
        _activeTabSubscription = shownTab
            .Skip(1)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_interaction is not null)
                {
                    Close();
                }
                else if (IsOpen.Value)
                {
                    RebuildSnapshot();
                }
            });
    }

    public ReactivePropertySlim<bool> IsOpen { get; } = new(false);

    public ReactivePropertySlim<string> Query { get; } = new(string.Empty);

    public ReadOnlyObservableCollection<CommandPaletteItemViewModel> FilteredCommands { get; }

    public ReactivePropertySlim<CommandPaletteItemViewModel?> SelectedCommand { get; } = new();

    public ReactivePropertySlim<bool> HasNoResults { get; } = new(false);

    public ReactivePropertySlim<CommandPalettePromptViewModel?> Prompt { get; } = new();

    public ReactivePropertySlim<bool> IsPrompting { get; } = new(false);

    public ReactivePropertySlim<string> Placeholder { get; } = new(Strings.CommandPalette_Placeholder);

    public void Toggle()
    {
        if (IsOpen.Value)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    public void Open()
    {
        Close();
        Query.Value = string.Empty;
        RebuildSnapshot();
        IsOpen.Value = true;
    }

    private void RebuildSnapshot()
    {
        // _snapshot / _stateChangeSubscriptions / _filteredCommands は同期化していないため、
        // UI スレッドからのみ呼び出されることを明示的にチェックする。
        Dispatcher.UIThread.VerifyAccess();

        _snapshot = _service.EnumerateCommands();

        // 旧購読を Dispose する前に新購読を確立し、Clear→Subscribe の隙間で通知が落ちる窓を排除する。
        // 重複期間は Throttle が吸収し、後で旧購読は破棄される。
        var newSubscriptions = new CompositeDisposable();

        // 同じハンドラーから複数のコマンドが来る場合 StateChanged の observable は同一インスタンスになるため
        // Distinct で重複購読を避ける。通知時はバースト抑止のため軽くスロットリングして RefreshFiltered する。
        foreach (IObservable<Unit> observable in _snapshot
            .Select(c => c.StateChanged)
            .OfType<IObservable<Unit>>()
            .Distinct())
        {
            CoalesceStateChanges(observable)
                .ObserveOnUIDispatcher()
                .Subscribe(_ =>
                {
                    if (IsOpen.Value)
                    {
                        RefreshFiltered();
                    }
                })
                .AddTo(newSubscriptions);
        }

        CompositeDisposable previous = _stateChangeSubscriptions;
        _stateChangeSubscriptions = newSubscriptions;
        previous.Dispose();

        // Throttle 経由ではなく即時に最新のスナップショットへ反映する
        RefreshFiltered();
    }

    // Throttle は通知が途切れるまで何も流さないため、再生中に毎フレーム動く再生ヘッドの通知では
    // 再生が止まるまで再評価されない。最初の通知から s_stateChangeThrottle 後に 1 回だけ流し、
    // その間に届いた通知はまとめる。
    private static IObservable<Unit> CoalesceStateChanges(IObservable<Unit> source)
    {
        return Observable.Create<Unit>(observer =>
        {
            int pending = 0;
            var timer = new SerialDisposable();
            IDisposable subscription = source.Subscribe(
                _ =>
                {
                    if (Interlocked.Exchange(ref pending, 1) != 0) return;
                    // 予約より先に器を差し替え、予約の代入が窓より遅れても次の窓のタイマーを取り消さないようにする。
                    var window = new SingleAssignmentDisposable();
                    timer.Disposable = window;
                    window.Disposable = Scheduler.Default.Schedule(s_stateChangeThrottle, () =>
                    {
                        // 流す前に解除し、解除後の通知が次の窓を開くようにする。解除前の変化はこの後の再評価が読む。
                        Volatile.Write(ref pending, 0);
                        observer.OnNext(Unit.Default);
                    });
                },
                observer.OnError,
                // 完了は流さない。流すとタイマーごと購読が破棄され、窓の途中の再評価が落ちる。
                // 購読は RebuildSnapshot と ReleaseCommands で破棄される。
                () => { });
            return new CompositeDisposable(subscription, timer);
        });
    }

    public void Close()
    {
        CommandPaletteInteractionSession? interaction = _interaction;
        _interaction = null;
        try
        {
            interaction?.Cancel();
        }
        catch (Exception ex)
        {
            ReportInteractionFailure(ex, "A command palette cancellation callback failed.");
        }
        finally
        {
            SetPrompt(null);
            Hide();
        }
    }

    private void Hide()
    {
        IsOpen.Value = false;
        ReleaseCommands();
    }

    private void ReleaseCommands()
    {
        SelectedCommand.Value = null;

        // パレットを閉じた時点で snapshot 内の closure に閉じ込めたハンドラー参照と購読を解放し、
        // 開いていない間にハンドラーや Subject を不必要に保持しないようにする。
        _filteredCommands.Clear();
        _snapshot = [];
        CompositeDisposable previous = _stateChangeSubscriptions;
        _stateChangeSubscriptions = [];
        previous.Dispose();
    }

    public Task ExecuteSelectedAsync()
    {
        if (Prompt.Value is { } prompt)
        {
            try
            {
                prompt.Submit(Query.Value);
            }
            catch (Exception ex)
            {
                Close();
                ReportInteractionFailure(ex, "A command palette validator failed.");
                return Task.CompletedTask;
            }

            return Task.CompletedTask;
        }

        if (_interaction is not null)
            return Task.CompletedTask;

        CommandPaletteItemViewModel? item = SelectedCommand.Value;
        if (item is { IsEnabled: true })
        {
            return ExecuteCommandAsync(item);
        }

        return Task.CompletedTask;
    }

    private async Task ExecuteCommandAsync(CommandPaletteItemViewModel item)
    {
        var interaction = new CommandPaletteInteractionSession(this, item.DisplayName);
        _interaction = interaction;
        try
        {
            Task operation = item.ExecuteAsync(interaction);

            // Ordinary commands still close immediately. A handler can request a prompt either
            // synchronously or after an await; only this invocation may reopen the palette.
            if (Prompt.Value is null)
                Hide();
            await operation;
        }
        catch (OperationCanceledException) when (interaction.CancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_interaction, interaction))
            {
