using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.UI.ViewModels;

/// <summary>
/// メンテナンス項目 1 行分。実行ボタン型 (IMaintenanceAction) と
/// ON/OFF トグル型 (IMaintenanceToggle) の両方をこの VM で扱う。
/// </summary>
public partial class CommandItemViewModel : ObservableObject, IProcessingOperation
{
    private readonly Func<CommandItemViewModel, Task> _run;
    private readonly Func<CommandItemViewModel, bool, Task> _setToggle;
    private readonly Func<CommandItemViewModel, string, Task>? _setChoice;
    private readonly Func<CommandItemViewModel, bool, Task>? _applyBatch;
    private readonly Func<CommandItemViewModel, Task>? _confirm;
    private bool _suppressToggleWrite;
    private int _pendingSelectionSaves;

    public bool IsSavingSelection => Volatile.Read(ref _pendingSelectionSaves) > 0;

    public IMaintenanceItem Item { get; }

    /// <summary>表示用ラベル (ローカライズ済み。辞書に訳が無ければ日本語マスター)。</summary>
    public string Label => App.Text(Item.LabelKey, Item.Label);

    /// <summary>項目と操作を区別できる、ローカライズ済みのアクセシビリティ名。</summary>
    public string RunAutomationName => $"{Label}: {App.Text("Button.Run", "実行")}";

    public string CancelAutomationName => $"{Label}: {App.Text("Button.Cancel", "中断")}";
    public string BatchOnAutomationName => $"{Label}: {App.Text("Button.BatchOn", "一括ON")}";
    public string BatchOffAutomationName => $"{Label}: {App.Text("Button.BatchOff", "一括OFF")}";

    /// <summary>表示用説明 (ローカライズ済み)。</summary>
    public string Description => App.Text(Item.DescriptionKey, Item.Description);

    /// <summary>現在状態とは区別して、設定の既定値を表示する。</summary>
    public string DefaultStateText
    {
        get
        {
            var environment = App.Text("Setting.DefaultEnvironment", "環境による／不明");
            string value;
            if (Item is IMaintenanceToggle toggle)
            {
                value = toggle.DefaultState switch { true => "ON", false => "OFF", null => environment };
            }
            else if (Item is IMaintenanceChoice choice)
            {
                var option = choice.Options.FirstOrDefault(o => o.IsDefault);
                value = option is null ? environment
                    : option.LabelKey is { } key ? App.Text(key, option.Label) : option.Label;
            }
            else if (Item is IMaintenanceBatchSetting)
            {
                value = App.Text("Setting.DefaultSystemManaged", "Windows / 各アプリの標準設定");
            }
            else
            {
                return string.Empty;
            }

            return App.Text("Setting.DefaultFormat", "既定: {0}", value);
        }
    }

    public bool RequiresReboot => Item.RequiresReboot;

    public bool AffectsExplorer => Item.AffectsExplorer;

    public bool IsLongRunning => Item.IsLongRunning;

    /// <summary>ON/OFF トグル型か (false なら実行ボタン型)。</summary>
    public bool IsToggle => Item is IMaintenanceToggle;

    public bool IsAction => Item is IMaintenanceAction;
    public bool IsBatchSetting => Item is IMaintenanceBatchSetting;

    /// <summary>選択式 (ドロップダウン) 型か。</summary>
    public bool IsChoice => Item is IMaintenanceChoice;

    /// <summary>ドロップダウンの選択肢 (選択式のときのみ非空)。</summary>
    public ObservableCollection<ChoiceOptionViewModel> ChoiceOptions { get; }

    /// <summary>アコーディオンに畳んで出すチェックボックス一覧 (対応しない項目では空)。</summary>
    public ObservableCollection<CheckListEntryViewModel> CheckListEntries { get; }

    /// <summary>チェックボックス一覧を持つか (アコーディオンの表示可否)。</summary>
    public bool HasCheckList => Item is IMaintenanceCheckList;

    public bool HasDynamicCheckList => Item is FileCleanupAction;

    public bool HasCheckListEntries => CheckListEntries.Count > 0;

    public bool CanExpandCheckList => HasCheckList && !IsRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckListSaveErrorText))]
    private bool hasCheckListSaveError;

    public string CheckListSaveErrorText => HasCheckListSaveError
        ? App.Text("CheckList.SaveFailed", "この選択の前回の保存に失敗しました（ログを確認してください）。") : string.Empty;

    /// <summary>アコーディオンが開いているか。</summary>
    private bool _isCheckListExpanded;
    public bool IsCheckListExpanded
    {
        get => _isCheckListExpanded;
        set
        {
            if (!CanExpandCheckList || !SetProperty(ref _isCheckListExpanded, value))
            {
                return;
            }
            OnPropertyChanged(nameof(CheckListChevron));
            if (value)
            {
                RefreshCheckListEntries();
            }
        }
    }

    /// <summary>開閉を示す三角。アイコン資産を増やさず、フォント非依存の記号で向きを示す。</summary>
    public string CheckListChevron => IsCheckListExpanded ? "▾" : "▸";

    /// <summary>アコーディオンの見出し (ローカライズ済み)。</summary>
    public string CheckListCaption => Item is IMaintenanceCheckList checkList
        ? App.Text(checkList.CheckListCaptionKey, checkList.CheckListCaption)
        : string.Empty;

    /// <summary>選択中の件数バッジ (例: 15/18)。</summary>
    public string CheckListSummary => $"{CheckListEntries.Count(e => e.IsSelected)}/{CheckListEntries.Count}";

    /// <summary>選択中の項目。ユーザー操作で変わったときだけ適用処理を走らせる。</summary>
    [ObservableProperty]
    private ChoiceOptionViewModel? selectedChoice;

    /// <summary>
    /// 親項目 (前提設定)。親が OFF の間は OS 側で連動して無効になるため、子は操作不可にする。
    /// </summary>
    public CommandItemViewModel? Parent { get; private set; }

    /// <summary>この項目にぶら下がる子項目 (無ければ空)。</summary>
    public IReadOnlyList<CommandItemViewModel> Children { get; private set; } = [];

    /// <summary>子項目を持つか (UI の入れ子表示の可否)。</summary>
    public bool HasChildren => Children.Count > 0;

    /// <summary>親子関係を結ぶ (カテゴリ VM が構築時に 1 回だけ呼ぶ)。</summary>
    public void AttachChildren(IReadOnlyList<CommandItemViewModel> children)
    {
        Children = children;
        foreach (var child in children)
        {
            child.Parent = this;
            child.NotifyParentStateChanged();
        }

        OnPropertyChanged(nameof(Children));
        OnPropertyChanged(nameof(HasChildren));
    }

    /// <summary>
    /// 親項目が子の操作を許しているか。親なし、または親から上がすべて状態既知かつ ON のときだけ true。
    /// トグル・選択・一括設定の可否で同じ条件を使うため 1 か所にまとめる。
    /// </summary>
    private bool ParentAllowsOperation => Parent is null || (Parent.ParentAllowsOperation && Parent.IsStateKnown && Parent.IsChecked);

    /// <summary>操作を止めている前提設定のうち、最も上のもの (無ければ null)。</summary>
    private CommandItemViewModel? BlockingAncestor
    {
        get
        {
            CommandItemViewModel? blocking = null;
            for (var ancestor = Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                // 状態の読込前は理由を出さない (読めなかったと分かってから出す)。
                if ((ancestor.IsStateKnown && !ancestor.IsChecked) || (!ancestor.IsStateKnown && ancestor._isGenericStateError))
                {
                    blocking = ancestor;
                }
            }

            return blocking;
        }
    }

    /// <summary>前提設定のために操作できない理由 (操作を止めていなければ空)。</summary>
    public string ParentHintText => BlockingAncestor switch
    {
        null => string.Empty,
        { IsStateKnown: true } off => App.Text("Note.ParentOff", "「{0}」が OFF のため操作できません", off.Label),
        var unknown => App.Text("Note.ParentUnknown", "「{0}」の状態を確認できないため操作できません", unknown.Label),
    };

    /// <summary>ドロップダウンを操作できるか (状態既知・非実行中・親が有効)。</summary>
    public bool CanChoose => IsStateKnown && !IsRunning && ParentAllowsOperation;

    /// <summary>直近に「実状態として確認できた」選択値 (適用できなかったときの戻し先)。</summary>
    private ChoiceOptionViewModel? _lastKnownChoice;

    private bool? _lastKnownToggleState;

    /// <summary>受付拒否時は、スイッチ操作・カスタム選択とも最後の確認済み状態へ戻す。</summary>
    public void RestorePreviousToggleState() => ApplyState(_lastKnownToggleState);

    /// <summary>
    /// 適用せずに表示だけ直前の既知値へ戻す。別操作の実行中で適用を断ったときに使い、
    /// 外部プロセスでの状態照会を伴わずに UI と実状態の食い違いを解消する。
    /// </summary>
    public void RestorePreviousSelection()
    {
        _suppressToggleWrite = true;
        try
        {
            SelectedChoice = _lastKnownChoice;
        }
        finally
        {
            _suppressToggleWrite = false;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    [NotifyPropertyChangedFor(nameof(CanExpandCheckList))]
    [NotifyPropertyChangedFor(nameof(IsAwaitingConfirmation))]
    private bool isRunning;

    /// <summary>走査で見つかり、削除の確認を待っている件数。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAwaitingConfirmation))]
    [NotifyPropertyChangedFor(nameof(ConfirmText))]
    private long pendingDeletionCount;

    public bool IsAwaitingConfirmation => PendingDeletionCount > 0 && !IsRunning;

    public string ConfirmText => App.Text("Confirm.ActionDelete", "{0} 件が見つかりました。削除すると元に戻せません。", PendingDeletionCount);

    public IAsyncRelayCommand ConfirmCommand { get; }

    public IRelayCommand DismissConfirmCommand { get; }

    /// <summary>トグルの現在状態 (ON = 最適化適用中)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleState))]
    private bool isChecked;

    /// <summary>既知のカスタム状態を区別し、選択した ON/OFF を既存の設定経路へ渡す。</summary>
    public bool? ToggleState
    {
        get => IsCustomState ? null : IsChecked;
        set
        {
            if (_suppressToggleWrite || !IsToggle || value is null)
            {
                return;
            }

            if (!CanToggle)
            {
                OnPropertyChanged();
                return;
            }

            // カスタム状態で内部値と同じ側を選んだときは値が変わらないため、直接適用する。
            if (IsCustomState && value == IsChecked)
            {
                _ = _setToggle(this, value.Value);
                return;
            }

            IsChecked = value.Value;
        }
    }

    public bool IsCustomState => IsStateKnown && Item is IMaintenanceToggle { IsCustomState: true };

    public bool CanShowToggle => IsToggle && IsStateKnown && !IsCustomState;

    public IReadOnlyList<string> CustomToggleOptions { get; } = ["ON", "OFF"];

    /// <summary>カスタム状態から適用する側を選ぶ。再照会後は選択前の表示へ戻す。</summary>
    public string? SelectedCustomToggleOption
    {
        get => null;
        set
        {
            if (!IsCustomState || !CanToggle || value is not ("ON" or "OFF"))
            {
                OnPropertyChanged();
                return;
            }

            ToggleState = value == "ON";
        }
    }

    /// <summary>トグル状態を読み取れたか。false の間はスイッチを無効表示する。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    private bool isStateKnown;

    /// <summary>
    /// トグルを操作可能か。状態既知かつ実行中でなく (多重操作レース防止)、親が有効なときのみ。
    /// </summary>
    public bool CanToggle => IsStateKnown && !IsRunning && ParentAllowsOperation;

    /// <summary>実行中のアクションをキャンセルするための CTS (実行中のみ非 null)。</summary>
    private CancellationTokenSource? _cts;

    /// <summary>実行中でキャンセルできる状態か (キャンセルボタンの表示制御)。</summary>
    [ObservableProperty]
    private bool canCancel;

    /// <summary>直近の実行結果の要約 (成功/失敗 + 出力)。未実行時は空。</summary>
    private Func<string> _resultText = static () => string.Empty;

    public string ResultText
    {
        get => _resultText();
        set => SetResultText(() => value);
    }

    internal void SetResultText(Func<string> render)
    {
        _resultText = render;
        OnPropertyChanged(nameof(ResultText));
    }

    /// <summary>状態読込の診断。操作結果と分け、再取得成功時にだけ消す。</summary>
    public string StateErrorText
    {
        // 前提設定が操作を止めている間は、その理由 (ParentHintText) だけを出す。
        get => _isGenericStateError && BlockingAncestor is not null
            ? string.Empty
            : _isGenericStateError && _stateDiagnostic is { } diagnostic
            ? App.Text(diagnostic.Key, diagnostic.Fallback)
            : _isGenericStateError
            ? App.Text(
                "Toggle.StateUnknown",
                "状態を取得できませんでした (管理者権限がないか、この PC では利用できない機能です。デバッグ起動は昇格されないため、通常起動でお試しください)")
            : _stateErrorText;
        set
        {
            // 明示的な診断は翻訳対象にせず、その内容を保持する。
            var wasGeneric = _isGenericStateError;
            _isGenericStateError = false;
            _stateDiagnostic = null;
            if (!SetProperty(ref _stateErrorText, value) && wasGeneric)
            {
                OnPropertyChanged();
            }
        }
    }

    private string _stateErrorText = string.Empty;
    private bool _isGenericStateError;
    private MaintenanceStateDiagnostic? _stateDiagnostic;

    private void ShowGenericStateError()
    {
        _stateDiagnostic = (Item as IMaintenanceToggle)?.StateDiagnostic;
        _isGenericStateError = true;
        OnPropertyChanged(nameof(StateErrorText));
    }

    /// <summary>実行中のライブ出力 (直近数行)。完了したらクリアされ ResultText に置き換わる。</summary>
    [ObservableProperty]
    private string progressText = string.Empty;

    [ObservableProperty]
    private bool lastRunFailed;

    [ObservableProperty]
    private bool lastRunWarning;

    public IAsyncRelayCommand RunCommand { get; }
    public IAsyncRelayCommand ApplyBatchOnCommand { get; }
    public IAsyncRelayCommand ApplyBatchOffCommand { get; }

    public IRelayCommand CancelCommand { get; }

    public CommandItemViewModel(
        IMaintenanceItem item,
        Func<CommandItemViewModel, Task> run,
        Func<CommandItemViewModel, bool, Task> setToggle,
        Func<CommandItemViewModel, string, Task>? setChoice = null,
        Func<CommandItemViewModel, bool, Task>? applyBatch = null,
        Func<CommandItemViewModel, Task>? confirm = null)
    {
        Item = item;
        _run = run;
        _setToggle = setToggle;
        _setChoice = setChoice;
        _applyBatch = applyBatch;
        _confirm = confirm;
        ChoiceOptions = item is IMaintenanceChoice choice
            ? [.. choice.Options.Select(o => new ChoiceOptionViewModel(o))]
            : [];
        CheckListEntries = [];
        RefreshCheckListEntries();
        RunCommand = new AsyncRelayCommand(() => _run(this), () => !IsRunning);
        ApplyBatchOnCommand = new AsyncRelayCommand(() => ApplyBatchAsync(true), CanApplyBatch);
        ApplyBatchOffCommand = new AsyncRelayCommand(() => ApplyBatchAsync(false), CanApplyBatch);
        CancelCommand = new RelayCommand(Cancel, () => CanCancel);
        ConfirmCommand = new AsyncRelayCommand(() => _confirm?.Invoke(this) ?? Task.CompletedTask, () => !IsRunning);
        DismissConfirmCommand = new RelayCommand(DismissConfirm);

        // 言語切替時にローカライズ済みプロパティを再評価する
        App.LocaleChanged += OnLocaleChanged;
    }

    /// <summary>
    /// 現在検出できるチェック項目で一覧を作り直す。
    /// キャッシュはアプリ起動中にも生成・削除されるため、開いた時と削除完了後に再評価する。
    /// </summary>
    internal void RefreshCheckListEntries()
    {
        if (Item is not IMaintenanceCheckList checkList)
        {
            return;
        }

        CheckListEntries.Clear();
        foreach (var entry in checkList.GetCheckListEntries())
        {
            CheckListEntries.Add(new CheckListEntryViewModel(entry, ApplyCheckListEntryAsync));
        }

        OnPropertyChanged(nameof(HasCheckList));
        OnPropertyChanged(nameof(HasCheckListEntries));
        OnPropertyChanged(nameof(CheckListSummary));
    }

    private void OnLocaleChanged()
    {
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(RunAutomationName));
        OnPropertyChanged(nameof(CancelAutomationName));
        OnPropertyChanged(nameof(BatchOnAutomationName));
        OnPropertyChanged(nameof(BatchOffAutomationName));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(DefaultStateText));
        OnPropertyChanged(nameof(CheckListCaption));
        OnPropertyChanged(nameof(CheckListSaveErrorText));
        OnPropertyChanged(nameof(ConfirmText));
        OnPropertyChanged(nameof(ParentHintText));
        if (_isGenericStateError)
        {
            OnPropertyChanged(nameof(StateErrorText));
        }
        foreach (var option in ChoiceOptions)
        {
            option.NotifyLocaleChanged();
        }

        foreach (var entry in CheckListEntries)
        {
            entry.NotifyLocaleChanged();
        }
    }

    /// <summary>
    /// チェックの変更を項目へ渡して保存する。保存に失敗しても操作は続けられるよう、
    /// 例外はログへ残して結果表示に理由を出すだけに留める。
    /// </summary>
    private async Task ApplyCheckListEntryAsync(CheckListEntryViewModel entry, bool selected)
    {
        Interlocked.Increment(ref _pendingSelectionSaves);
        try
        {
            OnPropertyChanged(nameof(IsSavingSelection));
            await ((IMaintenanceCheckList)Item).SetCheckListEntrySelectedAsync(entry.Value, selected);
            HasCheckListSaveError = false;
        }
        catch (Exception ex)
        {
            MaintenanceItemLog.Failure(Item.Id, Item.Label, "削除対象の選択保存",
                $"{entry.Value}: {ex.GetType().Name}: {ex.Message}");
            HasCheckListSaveError = true;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingSelectionSaves);
            OnPropertyChanged(nameof(IsSavingSelection));
        }

        OnPropertyChanged(nameof(CheckListSummary));
    }

    /// <summary>実行開始時に呼ぶ。キャンセル用トークンを生成して返す。</summary>
    public CancellationToken BeginRun()
    {
        _cts = new CancellationTokenSource();
        CanCancel = Item.SupportsCancellation;
        return _cts.Token;
    }

    /// <summary>実行終了時に呼ぶ。キャンセル用トークンを破棄する。</summary>
    public void EndRun()
    {
        CanCancel = false;
        _cts?.Dispose();
        _cts = null;
    }

    internal void ApplyResultStatus(MaintenanceActionStatus status)
    {
        LastRunFailed = status == MaintenanceActionStatus.Failed;
        LastRunWarning = status == MaintenanceActionStatus.Partial;
    }

    private void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 既に完了・破棄済みは無視
        }
    }

    /// <summary>
    /// 選択式の現在値を UI へ反映する (適用処理は走らせない)。
    /// 一覧に無い値 (別ツールで設定された数値など) が返った場合は、その値を選択肢へ足して現状を隠さない。
    /// </summary>
    public void ApplySelectedValue(string? value)
    {
        _suppressToggleWrite = true;
        try
        {
            if (value is null)
            {
                IsStateKnown = false;
                ShowGenericStateError();
                return;
            }

            var option = ChoiceOptions.FirstOrDefault(o => o.Value == value);
            if (option is null)
            {
                option = new ChoiceOptionViewModel(new MaintenanceChoiceOption(value, value));
                ChoiceOptions.Add(option);
            }

            SelectedChoice = option;
            _lastKnownChoice = option;
            IsStateKnown = true;
            StateErrorText = string.Empty;
        }
        finally
        {
            _suppressToggleWrite = false;
        }
    }

    /// <summary>状態読み取り結果を UI 通知なしの副作用ゼロで反映する。</summary>
    public void ApplyState(bool? state)
    {
        _suppressToggleWrite = true;
        try
        {
            if (state is null)
            {
                IsStateKnown = false;
                ShowGenericStateError();
            }
            else
            {
                _lastKnownToggleState = state.Value;
                IsChecked = state.Value;
                IsStateKnown = true;
                StateErrorText = string.Empty;
            }
        }
        finally
        {
            _suppressToggleWrite = false;
            OnPropertyChanged(nameof(IsCustomState));
            OnPropertyChanged(nameof(CanShowToggle));
            OnPropertyChanged(nameof(ToggleState));
            OnPropertyChanged(nameof(SelectedCustomToggleOption));
            // 読み取り失敗は状態の値を変えないことがあるため、子の操作可否と理由をここでも更新する。
            foreach (var child in Children)
            {
                child.NotifyParentStateChanged();
            }
        }
    }

    partial void OnIsCheckedChanged(bool value)
    {
        // 親が OFF になったら子は操作不可になるので、子の活性表示を更新する。
        foreach (var child in Children)
        {
            child.NotifyParentStateChanged();
        }

        if (_suppressToggleWrite || !IsToggle)
        {
            return;
        }

        _ = _setToggle(this, value);
    }

    partial void OnIsStateKnownChanged(bool value)
    {
        foreach (var child in Children)
        {
            child.NotifyParentStateChanged();
        }
    }

    private void NotifyParentStateChanged()
    {
        OnPropertyChanged(nameof(CanChoose));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(ParentHintText));
        OnPropertyChanged(nameof(StateErrorText));
        ApplyBatchOnCommand.NotifyCanExecuteChanged();
        ApplyBatchOffCommand.NotifyCanExecuteChanged();
        foreach (var child in Children)
        {
            child.NotifyParentStateChanged();
        }
    }

    private void DismissConfirm()
    {
        if (IsRunning)
        {
            return;
        }

        (Item as IMaintenanceConfirmedAction)?.DiscardScan();
        PendingDeletionCount = 0;
        ResultText = string.Empty;
    }

    partial void OnSelectedChoiceChanged(ChoiceOptionViewModel? value)
    {
        if (_suppressToggleWrite || !IsChoice || value is null || _setChoice is null)
        {
            return;
        }

        _ = _setChoice(this, value.Value);
    }

    partial void OnIsRunningChanged(bool value)
    {
        RunCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
        ApplyBatchOnCommand.NotifyCanExecuteChanged();
        ApplyBatchOffCommand.NotifyCanExecuteChanged();
    }

    private bool CanApplyBatch() => IsBatchSetting && !IsRunning && _applyBatch is not null && ParentAllowsOperation;

    private Task ApplyBatchAsync(bool enabled) =>
        CanApplyBatch() ? _applyBatch!(this, enabled) : Task.CompletedTask;

    partial void OnCanCancelChanged(bool value) => CancelCommand.NotifyCanExecuteChanged();
}

/// <summary>
/// チェックボックス一覧の 1 行分。削除対象のパス、またはサインイン時に実行する項目 1 件を表す。
/// チェックの変更はその場で設定へ保存する (「適用」ボタンを挟まない)。
/// </summary>
public sealed partial class CheckListEntryViewModel : ObservableObject
{
    private readonly MaintenanceCheckListEntry _entry;
    private readonly Func<CheckListEntryViewModel, bool, Task> _apply;
    private bool _suppressWrite;

    public CheckListEntryViewModel(
        MaintenanceCheckListEntry entry,
        Func<CheckListEntryViewModel, bool, Task> apply)
    {
        _entry = entry;
        _apply = apply;
        _suppressWrite = true;
        IsSelected = entry.IsSelected;
        _suppressWrite = false;
    }

    /// <summary>設定へ保存する識別子 (パス、またはクリーンアップ項目の Id)。</summary>
    public string Value => _entry.Value;

    /// <summary>表示名。翻訳キーを持つ行だけ辞書から引き、パスのような言語非依存の値はそのまま出す。</summary>
    public string Display => _entry.LabelKey is { } key ? App.Text(key, _entry.Label) : _entry.Label;

    [ObservableProperty]
    private bool isSelected;

    public void NotifyLocaleChanged() => OnPropertyChanged(nameof(Display));

    partial void OnIsSelectedChanged(bool value)
    {
        if (_suppressWrite)
        {
            return;
        }

        _ = _apply(this, value);
    }
}

/// <summary>ドロップダウンの選択肢 1 つ分。表示名は言語切替で再評価する。</summary>
public sealed class ChoiceOptionViewModel(MaintenanceChoiceOption option) : ObservableObject
{
    public string Value => option.Value;

    /// <summary>
    /// 表示名。翻訳キーを持つ選択肢だけ辞書から引き、数値のような言語非依存の値はそのまま出す。
    /// 既定の選択肢には「(既定)」を添えて、Windows 標準がどれか分かるようにする。
    /// </summary>
    public string Display
    {
        get
        {
            var label = option.LabelKey is { } key ? App.Text(key, option.Label) : option.Label;
            return option.IsDefault ? $"{label} ({App.Text("Choice.Default", "既定")})" : label;
        }
    }

    public void NotifyLocaleChanged() => OnPropertyChanged(nameof(Display));

    public override string ToString() => Display;
}
