using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HandpickerStudio;

public partial class MainWindow
{
    private const string PaneTabDragFormat = "HandpickerStudio.PaneTab";
    private TabItem[] defaultLeftTabs = [];
    private TabItem[] defaultRightTabs = [];
    private TabItem? draggedPaneTab;
    private Point tabDragStart;
    private GridLength leftPaneWidth = new(300);

    private void InitializePaneTabs()
    {
        defaultLeftTabs = LeftPaneTabs.Items.Cast<TabItem>().ToArray();
        defaultRightTabs = ImageFilterTabs.Items.Cast<TabItem>().ToArray();
        foreach (var pane in new[] { LeftPaneTabs, ImageFilterTabs })
        {
            pane.PreviewMouseLeftButtonDown += BeginPaneTabDrag;
            pane.PreviewDragOver += PaneTabDragOver;
            pane.PreviewDrop += DropPaneTab;
        }
        PreviewMouseMove += TrackPaneTabDrag;
        PreviewMouseLeftButtonUp += (_, _) => draggedPaneTab = null;
    }

    private void RestorePaneTabs()
    {
        if (viewModel.PaneTabs is not { } saved)
            return;

        var tabs = defaultLeftTabs.Concat(defaultRightTabs).ToDictionary(tab => tab.Name, StringComparer.Ordinal);
        var used = new HashSet<TabItem>();
        TabItem[] left = Resolve(saved.Left);
        TabItem[] right = Resolve(saved.Right);
        LeftPaneTabs.Items.Clear();
        ImageFilterTabs.Items.Clear();
        foreach (var tab in left.Concat(defaultLeftTabs.Where(tab => !used.Contains(tab))))
            LeftPaneTabs.Items.Add(tab);
        foreach (var tab in right.Concat(defaultRightTabs.Where(tab => !used.Contains(tab))))
            ImageFilterTabs.Items.Add(tab);
        SetLeftPaneVisible(LeftPaneTabs.HasItems);

        TabItem[] Resolve(string[]? order) => (order ?? [])
            .Where(id => id is not null && tabs.ContainsKey(id)).Select(id => tabs[id]).Where(used.Add).ToArray();
    }

    private void OpenPaneTab(TabItem tab)
    {
        if (ImageFilterTabs.Items.Contains(tab))
        {
            SetCommentPaneVisible(true);
            ImageFilterTabs.SelectedItem = tab;
        }
        else
        {
            SetLeftPaneVisible(true);
            LeftPaneTabs.SelectedItem = tab;
            RefreshCommentArchiveButtons();
            _ = ShowSelectedCommentAsync();
        }
    }

    private void SetLeftPaneVisible(bool visible)
    {
        if (visible == (LeftPaneTabs.Visibility == Visibility.Visible))
            return;
        if (!visible)
            leftPaneWidth = LeftPaneColumn.Width;
        LeftPaneColumn.MinWidth = visible ? 212 : 0;
        LeftPaneColumn.Width = visible ? leftPaneWidth : new GridLength(0);
        LeftPaneTabs.Visibility = CheckpointPaneSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsCommentPaneAvailable => LeftPaneTabs.Items.Contains(CommentSearchTab) || CommentPaneToggle.IsChecked == true;

    private void BeginPaneTabDrag(object sender, MouseButtonEventArgs e)
    {
        draggedPaneTab = null;
        if (!viewModel.CanSave || operationRunning || commentArchivePreparation is not null ||
            e.OriginalSource is not DependencyObject source || sender is not TabControl pane ||
            ItemsControl.ContainerFromElement(pane, source) is not TabItem tab)
            return;
        draggedPaneTab = tab;
        tabDragStart = e.GetPosition(this);
    }

    private void TrackPaneTabDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            draggedPaneTab = null;
        if (draggedPaneTab is not { } tab)
            return;
        Vector movement = e.GetPosition(this) - tabDragStart;
        if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        draggedPaneTab = null;
        bool rightPaneRevealed = CommentPaneToggle.IsChecked != true;
        if (rightPaneRevealed)
            DisplayRightPane(true);
        if (!LeftPaneTabs.HasItems)
            SetLeftPaneVisible(true);
        try
        {
            DragDrop.DoDragDrop(tab, new DataObject(PaneTabDragFormat, tab.Name), DragDropEffects.Move);
        }
        finally
        {
            if (rightPaneRevealed && CommentPaneToggle.IsChecked != true)
                DisplayRightPane(false);
            if (!LeftPaneTabs.HasItems)
                SetLeftPaneVisible(false);
            if (!ImageFilterTabs.HasItems && CommentPaneToggle.IsChecked == true)
                SetCommentPaneVisible(false);
        }
    }

    private void PaneTabDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(PaneTabDragFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void DropPaneTab(object sender, DragEventArgs e)
    {
        if (sender is not TabControl target || e.Data.GetData(PaneTabDragFormat) is not string id ||
            defaultLeftTabs.Concat(defaultRightTabs).FirstOrDefault(tab => tab.Name == id) is not { } moving)
            return;
        var source = LeftPaneTabs.Items.Contains(moving) ? LeftPaneTabs : ImageFilterTabs;
        int insertion = target.Items.Count;
        if (e.OriginalSource is DependencyObject element && ItemsControl.ContainerFromElement(target, element) is TabItem neighbor)
        {
            insertion = target.Items.IndexOf(neighbor);
            if (e.GetPosition(neighbor).X > neighbor.ActualWidth / 2)
                insertion++;
        }
        MovePaneTab(source, target, moving, insertion);
        e.Handled = true;
    }

    private void MovePaneTab(TabControl source, TabControl target, TabItem moving, int insertion)
    {
        int original = source.Items.IndexOf(moving);
        if (source == target && original < insertion)
            insertion--;
        if (source != target || original != insertion)
        {
            source.Items.Remove(moving);
            target.Items.Insert(insertion, moving);
            viewModel.SavePaneTabs(new(TabIds(LeftPaneTabs), TabIds(ImageFilterTabs)));
        }
        OpenPaneTab(moving);

        static string[] TabIds(TabControl pane) => pane.Items.Cast<TabItem>().Select(tab => tab.Name).ToArray();
    }
}
