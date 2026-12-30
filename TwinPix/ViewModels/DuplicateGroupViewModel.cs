using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TwinPix.Models;
using TwinPix.Services;

namespace TwinPix.ViewModels;

public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly Action _onGroupStatsChanged;
    private readonly Action<DuplicateGroupViewModel> _onDeleteGroupRequested;
    private readonly Action<DuplicateGroupViewModel> _onIgnoreGroupRequested;

    public DuplicateGroupViewModel(
        DuplicateGroupResult result,
        Action onGroupStatsChanged,
        Action<DuplicateItemViewModel> onInspectRequested,
        Action<DuplicateItemViewModel> onDeleteItemRequested,
        Action<DuplicateGroupViewModel> onDeleteGroupRequested,
        Action<DuplicateGroupViewModel> onIgnoreGroupRequested)
    {
        GroupNumber = result.GroupIndex;
        IsContentBased = result.Items.Any(i => i.Image.Embedding is not null);
        _onGroupStatsChanged = onGroupStatsChanged;
        _onDeleteGroupRequested = onDeleteGroupRequested;
        _onIgnoreGroupRequested = onIgnoreGroupRequested;
        Items = new ObservableCollection<DuplicateItemViewModel>();

        foreach (DuplicateMatchItem match in result.Items)
        {
            Items.Add(new DuplicateItemViewModel(
                match,
                this,
                OnChildKeepChanged,
                onInspectRequested,
                onDeleteItemRequested));
        }
    }

    public ObservableCollection<DuplicateItemViewModel> Items { get; }

    /// <summary>
    /// 组内是否为内容相似的不同照片。此时每张都可能值得保留，默认全部保留，由用户挑选后才标记待删。
    /// </summary>
    public bool IsContentBased { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupTitle))]
    public partial int GroupNumber { get; set; }

    public string GroupTitle => $"第 {GroupNumber} 组";

    public int TotalCount => Items.Count;

    public int KeepCount => Items.Count(i => i.IsKeep);

    public int RecycleCount => Items.Count(i => !i.IsKeep);

    public bool HasNoKeepWarning => Items.Count > 0 && KeepCount == 0;

    public long ReclaimableBytes => Items.Where(i => !i.IsKeep).Sum(i => i.Record.FileSizeBytes);

    public string SummaryText => RecycleCount > 0
        ? $"{TotalCount} 张 · 可释放 {ImageFormatCatalog.FormatFileSize(ReclaimableBytes)}"
        : $"{TotalCount} 张 · 全部保留";

    public DuplicateItemViewModel? AnchorOrRecommendedItem
        => Items.FirstOrDefault(i => i.IsRecommended) ?? Items.FirstOrDefault();

    public void ApplyKeepStrategy(KeepSelectionStrategy strategy, bool updateKeep = true, bool notifyGlobal = true)
    {
        if (Items.Count == 0)
        {
            return;
        }

        DuplicateItemViewModel best = Items[0];
        for (int i = 1; i < Items.Count; i++)
        {
            if (KeepRecommendationHelper.CompareKeepPriority(Items[i].Record, best.Record, strategy) < 0)
            {
                best = Items[i];
            }
        }

        foreach (DuplicateItemViewModel item in Items)
        {
            bool isWinner = ReferenceEquals(item, best);
            item.SetKeepSilently(keep: updateKeep ? isWinner : item.IsKeep, recommended: isWinner);
        }

        RaiseLocalStatsChanged();
        if (notifyGlobal)
        {
            _onGroupStatsChanged();
        }
    }

    public void SetAllKeep(bool keep, bool notifyGlobal = true)
    {
        foreach (DuplicateItemViewModel item in Items)
        {
            item.SetKeepSilently(keep, item.IsRecommended);
        }

        RaiseLocalStatsChanged();
        if (notifyGlobal)
        {
            _onGroupStatsChanged();
        }
    }

    public void KeepOnly(DuplicateItemViewModel target)
    {
        foreach (DuplicateItemViewModel item in Items)
        {
            item.SetKeepSilently(ReferenceEquals(item, target), item.IsRecommended);
        }

        RaiseLocalStatsChanged();
        _onGroupStatsChanged();
    }

    public void NotifyItemsMutated()
    {
        RaiseLocalStatsChanged();
    }

    private void OnChildKeepChanged(DuplicateItemViewModel _)
    {
        RaiseLocalStatsChanged();
        _onGroupStatsChanged();
    }

    private void RaiseLocalStatsChanged()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(KeepCount));
        OnPropertyChanged(nameof(RecycleCount));
        OnPropertyChanged(nameof(HasNoKeepWarning));
        OnPropertyChanged(nameof(ReclaimableBytes));
        OnPropertyChanged(nameof(SummaryText));
        DeleteUncheckedInGroupCommand.NotifyCanExecuteChanged();
    }

    private bool CanDeleteUncheckedInGroup() => RecycleCount > 0;

    [RelayCommand(CanExecute = nameof(CanDeleteUncheckedInGroup))]
    private void DeleteUncheckedInGroup() => _onDeleteGroupRequested(this);

    [RelayCommand]
    private void IgnoreGroup() => _onIgnoreGroupRequested(this);
}
