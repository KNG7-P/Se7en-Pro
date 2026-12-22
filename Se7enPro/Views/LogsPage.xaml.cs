using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Se7enPro.ViewModels;

namespace Se7enPro.Views;

public partial class LogsPage : UserControl
{
    private LogsViewModel? _viewModel;
    private ScrollViewer? _scrollViewer;
    private bool _follow = true;
    private bool _scrollQueued;
    private bool _dragging;

    public LogsPage()
    {
        InitializeComponent();
        LogListBox.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta > 0 && _scrollViewer is { VerticalOffset: > 0 }) PauseFollow();
        };
        LogListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScrollChanged));
        LogListBox.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDragStarted), true);
        LogListBox.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDragCompleted), true);
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void AttachViewModel(LogsViewModel? vm)
    {
        if (ReferenceEquals(_viewModel, vm)) return;

        if (_viewModel is not null)
        {
            ((INotifyCollectionChanged)_viewModel.FilteredLines).CollectionChanged -= OnLinesChanged;
            _viewModel.IsDraggingScrollBar = false;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = vm;

        if (_viewModel is not null)
        {
            _follow = _viewModel.AutoScroll;
            ((INotifyCollectionChanged)_viewModel.FilteredLines).CollectionChanged += OnLinesChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded)
        {
            AttachViewModel(e.NewValue as LogsViewModel);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var vm = DataContext as LogsViewModel ?? App.Services?.GetService<LogsViewModel>();
        if (DataContext is null && vm is not null) DataContext = vm;
        AttachViewModel(vm);

        _scrollViewer = FindVisualChild<ScrollViewer>(LogListBox);
        if (_follow) QueueScrollToEnd();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _dragging = false;
        AttachViewModel(null);
        _scrollViewer = null;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LogsViewModel.AutoScroll) || _viewModel is null) return;
        _follow = _viewModel.AutoScroll;
        if (_follow) QueueScrollToEnd();
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_follow && e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
        {
            QueueScrollToEnd();
        }
    }

    private void QueueScrollToEnd()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollQueued = false;
            if (!_follow || _dragging || !IsVisible) return;
            _scrollViewer ??= FindVisualChild<ScrollViewer>(LogListBox);
            if (_scrollViewer is not null)
            {
                _scrollViewer.ScrollToBottom();
            }
        });
    }

    private void PauseFollow()
    {
        _follow = false;
        if (_viewModel is { AutoScroll: true }) _viewModel.AutoScroll = false;
    }

    private void OnDragStarted(object sender, DragStartedEventArgs e)
    {
        _dragging = true;
        if (_viewModel != null) _viewModel.IsDraggingScrollBar = true;
        PauseFollow();
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false;
        if (_viewModel == null) return;
        _viewModel.IsDraggingScrollBar = false;
        if (_scrollViewer != null && IsAtBottom(_scrollViewer)) _viewModel.AutoScroll = true;
    }

    private void OnLogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer) return;
        _scrollViewer = viewer;
        if (_dragging || e.ExtentHeightChange != 0) return;
        if (e.VerticalChange < 0 && !IsAtBottom(viewer)) PauseFollow();
        else if (e.VerticalChange > 0 && !_follow && IsAtBottom(viewer) && _viewModel != null)
            _viewModel.AutoScroll = true;
    }

    private static bool IsAtBottom(ScrollViewer viewer) =>
        viewer.ScrollableHeight <= 0 || viewer.ScrollableHeight - viewer.VerticalOffset <= 2.0;

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var sub = FindVisualChild<T>(child);
            if (sub is not null) return sub;
        }
        return null;
    }
}
