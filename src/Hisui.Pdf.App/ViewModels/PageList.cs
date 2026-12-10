using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>The page list of a document. <see cref="ReplaceAll"/> swaps every page in one Reset notification: a Clear
/// followed by one Add per page raised an event per page, and each one re-ran the listeners (the view model's page
/// commands and texts, the thumbnail list, the continuous view) on the UI thread, hundreds of times for a long document.</summary>
public sealed class PageList : ObservableCollection<PageItemViewModel>
{
    public void ReplaceAll(IEnumerable<PageItemViewModel> pages)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var page in pages) Items.Add(page);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
