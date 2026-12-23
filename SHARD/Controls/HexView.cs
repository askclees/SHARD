using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SHARD.Controls;

/// <summary>
/// Renders a byte array as a classic  offset | hex | ASCII  hex dump, with
/// optional coloured highlights over arbitrary byte ranges.
///
/// Usage:
///   &lt;controls:HexView Data="{Binding MyBytes}" Highlights="{Binding MyHighlights}" /&gt;
///
/// Wrap in a ScrollViewer — the control reports its full unclipped size.
/// Click to place a cursor; drag, Shift+click or Shift+arrow keys to select a range; arrow keys
/// move the cursor. Ctrl+C copies the selection as hex, or as text when it was made in the text column.
/// The right-click menu copies as hex or text, and marks the start and end of a block to select
/// exactly; a view's own ContextMenu items are kept above these.
/// </summary>
public sealed class HexView : Control
{
    // Column layout: see HexLayout.
    private const int BytesPerRow = HexLayout.BytesPerRow;
    private const int ColHex      = HexLayout.ColHex;
    private const int ColAscii    = HexLayout.ColAscii;
    private const int TotalCols   = HexLayout.TotalCols;

    private static readonly Typeface Mono = new("Courier New");
    private const double Em = 12.0;

    // ── Styled properties ─────────────────────────────────────────────────────

    public static readonly StyledProperty<byte[]?> DataProperty =
        AvaloniaProperty.Register<HexView, byte[]?>(nameof(Data));

    public static readonly StyledProperty<IReadOnlyList<HexHighlight>?> HighlightsProperty =
        AvaloniaProperty.Register<HexView, IReadOnlyList<HexHighlight>?>(nameof(Highlights));

    public static readonly StyledProperty<bool> UseDecimalOffsetsProperty =
        AvaloniaProperty.Register<HexView, bool>(nameof(UseDecimalOffsets), defaultValue: false);

    public static readonly StyledProperty<bool> ShowHighlightsProperty =
        AvaloniaProperty.Register<HexView, bool>(nameof(ShowHighlights), defaultValue: true);

    public byte[]? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IReadOnlyList<HexHighlight>? Highlights
    {
        get => GetValue(HighlightsProperty);
        set => SetValue(HighlightsProperty, value);
    }

    /// <summary>When true, the offset column shows decimal; otherwise hexadecimal.</summary>
    public bool UseDecimalOffsets
    {
        get => GetValue(UseDecimalOffsetsProperty);
        set => SetValue(UseDecimalOffsetsProperty, value);
    }

    /// <summary>When false, highlight backgrounds are not drawn.</summary>
    public bool ShowHighlights
    {
        get => GetValue(ShowHighlightsProperty);
        set => SetValue(ShowHighlightsProperty, value);
    }

    public static readonly StyledProperty<int> CursorOffsetProperty =
        AvaloniaProperty.Register<HexView, int>(nameof(CursorOffset), defaultValue: -1);

    /// <summary>Byte offset of the last clicked position, or -1 when no cursor is set.</summary>
    public int CursorOffset
    {
        get => GetValue(CursorOffsetProperty);
        private set => SetValue(CursorOffsetProperty, value);
    }

    static HexView()
    {
        DataProperty.Changed.AddClassHandler<HexView>((v, _) => { v.ClearSelection(); v.InvalidateMeasure(); v.InvalidateVisual(); });
        HighlightsProperty.Changed.AddClassHandler<HexView>((v, _) => v.InvalidateVisual());
        UseDecimalOffsetsProperty.Changed.AddClassHandler<HexView>((v, _) => v.InvalidateVisual());
        ShowHighlightsProperty.Changed.AddClassHandler<HexView>((v, _) => v.InvalidateVisual());
    }

    public HexView()
    {
        Focusable = true;
    }

    // ── Parent ScrollViewer scroll-lock ───────────────────────────────────────
    //
    // Avalonia can scroll the parent ScrollViewer back to offset 0 whenever the
    // HexView gains focus — either via base.OnPointerPressed auto-focusing on a
    // left-click, or via focus being restored to HexView after a popup (e.g. the
    // right-click context menu) closes.
    //
    // We fix this by:
    //  • subscribing to both ScrollViewer AND ScrollContentPresenter PropertyChanged
    //    so we catch the Offset change no matter which layer applies it;
    //  • suppressing RequestBringIntoViewEvent so keyboard-navigation focus doesn't
    //    trigger a scroll either;
    //  • locking in OnGotFocus (not just OnPointerPressed) so that the focus-return
    //    after a popup close is also protected;
    //  • releasing the lock at Background priority, which outlives the layout pass
    //    that would otherwise apply the unwanted scroll.

    private ScrollViewer?          _parentSv;
    private ScrollContentPresenter? _parentPresenter;
    private Vector?                 _scrollLock;
    private bool                    _inScrollRestore;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _parentSv        = this.FindAncestorOfType<ScrollViewer>();
        _parentPresenter = this.FindAncestorOfType<ScrollContentPresenter>();
        if (_parentSv        is not null) _parentSv.PropertyChanged        += OnSvPropertyChanged;
        if (_parentPresenter is not null) _parentPresenter.PropertyChanged += OnPresenterPropertyChanged;
        EnsureContextMenu();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_parentSv        is not null) _parentSv.PropertyChanged        -= OnSvPropertyChanged;
        if (_parentPresenter is not null) _parentPresenter.PropertyChanged -= OnPresenterPropertyChanged;
        _parentSv = null;
        _parentPresenter = null;
    }

    // Veto any Offset change on either layer while the lock is held.
    private void OnSvPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_scrollLock is not { } locked || _inScrollRestore) return;
        if (e.Property.Name != "Offset") return;
        _inScrollRestore = true;
        ((ScrollViewer)sender!).Offset = locked;
        _inScrollRestore = false;
    }

    private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_scrollLock is not { } locked || _inScrollRestore) return;
        if (e.Property.Name != "Offset") return;
        _inScrollRestore = true;
        if (_parentSv is not null) _parentSv.Offset = locked;
        _inScrollRestore = false;
    }

    // Lock before base.OnGotFocus so we catch BringIntoView called inside it,
    // and also catch focus-return after a popup (ContextMenu) closes.
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        _scrollLock = _parentSv?.Offset ?? default;
        base.OnGotFocus(e);
        Dispatcher.UIThread.Post(() => _scrollLock = null, DispatcherPriority.Background);
    }

    // ── Font metrics (initialised lazily on first render) ─────────────────────

    private double _cw;  // character width
    private double _lh;  // line height

    private void EnsureMetrics()
    {
        if (_cw > 0) return;
        var ft = new FormattedText("X", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                   Mono, Em, Brushes.White);
        _cw = ft.Width;
        _lh = ft.Height + 2;
    }

    // ── Measure ───────────────────────────────────────────────────────────────

    protected override Size MeasureOverride(Size available)
    {
        EnsureMetrics();
        var data = Data;
        if (data is not { Length: > 0 }) return new Size(0, 0);
        int rows = (data.Length + BytesPerRow - 1) / BytesPerRow;
        return new Size(TotalCols * _cw, rows * _lh);
    }

    // ── Hovered-field label (bound in the toolbar TextBlock) ─────────────────

    public static readonly StyledProperty<string?> HoveredLabelProperty =
        AvaloniaProperty.Register<HexView, string?>(nameof(HoveredLabel));

    /// <summary>The label of the highlighted field under the mouse; when there is none, the offset of
    /// a block end waiting for the other end to be set.</summary>
    public string? HoveredLabel
    {
        get => GetValue(HoveredLabelProperty);
        private set => SetValue(HoveredLabelProperty, value);
    }

    private string? _lastLabel;

    // ── Selection info / length ───────────────────────────────────────────────

    public static readonly StyledProperty<string?> SelectionInfoProperty =
        AvaloniaProperty.Register<HexView, string?>(nameof(SelectionInfo));

    /// <summary>Human-readable selection length, e.g. "12 bytes  (0x0C)". Null when no range is selected.</summary>
    public string? SelectionInfo
    {
        get => GetValue(SelectionInfoProperty);
        private set => SetValue(SelectionInfoProperty, value);
    }

    public static readonly StyledProperty<int> SelectionLengthProperty =
        AvaloniaProperty.Register<HexView, int>(nameof(SelectionLength), defaultValue: 0);

    /// <summary>Number of bytes in the current selection range; 0 when no range is selected.</summary>
    public int SelectionLength
    {
        get => GetValue(SelectionLengthProperty);
        private set => SetValue(SelectionLengthProperty, value);
    }

    private void UpdateSelectionInfo()
    {
        if (_selStart < 0 || _selEnd < 0 || _selStart == _selEnd)
        {
            SelectionInfo  = null;
            SelectionLength = 0;
            return;
        }

        int lo  = Math.Min(_selStart, _selEnd);
        int hi  = Math.Max(_selStart, _selEnd);
        int len = hi - lo + 1;

        SelectionInfo   = $"{len} byte{(len == 1 ? "" : "s")}  (0x{len:X})";
        SelectionLength = len;
    }

    // ── Selection / cursor ────────────────────────────────────────────────────

    private int       _selStart  = -1;   // anchor: where the selection started
    private int       _selEnd    = -1;   // the end that moves with the mouse or Shift+arrow keys
    private HexColumn _selColumn = HexColumn.Hex;
    private bool      _isDragging;

    private void ClearSelection()
    {
        StopDrag();
        _block.Clear();   // a block belongs to the page or frame it was marked on
        UpdateStatusLabel();
        _selStart      = -1;
        _selEnd        = -1;
        CursorOffset   = -1;
        SelectionInfo  = null;
        SelectionLength = 0;
    }

    // ── Scroll to offset ──────────────────────────────────────────────────────

    /// <summary>Scrolls the parent <see cref="ScrollViewer"/> to bring the row containing
    /// <paramref name="byteOffset"/> to the top of the viewport.</summary>
    public void ScrollToByteOffset(int byteOffset)
    {
        _scrollLock = null;   // programmatic scroll must not be blocked by a held lock
        EnsureMetrics();
        if (_lh <= 0 || _parentSv is null) return;
        int row = Math.Max(0, byteOffset / BytesPerRow);
        _parentSv.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(0, row * _lh));
    }

    /// <summary>Scrolls the parent <see cref="ScrollViewer"/> the least distance that brings the row
    /// containing <paramref name="byteOffset"/> fully into view.</summary>
    private void EnsureByteVisible(int byteOffset)
    {
        EnsureMetrics();
        if (_lh <= 0 || _parentSv is null) return;
        double top    = byteOffset / BytesPerRow * _lh;
        double offset = _parentSv.Offset.Y;
        double height = _parentSv.Viewport.Height;
        double target = top < offset                ? top
                      : top + _lh > offset + height ? top + _lh - height
                      : offset;
        ScrollVerticallyTo(target);
    }

    /// <summary>Sets the parent <see cref="ScrollViewer"/>'s vertical offset, kept within its range,
    /// and returns how far it actually moved.</summary>
    private double ScrollVerticallyTo(double y)
    {
        if (_parentSv is null) return 0;
        _scrollLock = null;   // programmatic scroll must not be blocked by a held lock
        double old = _parentSv.Offset.Y;
        double max = Math.Max(0, _parentSv.Extent.Height - _parentSv.Viewport.Height);
        double now = Math.Clamp(y, 0, max);
        if (now != old)
            _parentSv.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(_parentSv.Offset.X, now));
        return now - old;
    }

    /// <summary>Moves the cursor to <paramref name="byteOffset"/> without scrolling.</summary>
    public void SetCursorOffset(int byteOffset)
    {
        DropCompletedBlock();
        _selStart      = byteOffset;
        _selEnd        = byteOffset;
        CursorOffset   = byteOffset;
        SelectionInfo  = null;
        SelectionLength = 0;
        InvalidateVisual();
    }

    // ── Pointer input ─────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        EnsureMetrics();
        int hit = HitTestByte(e.GetPosition(this), out var column);

        // Pre-lock before any focus change (OnGotFocus re-locks too, but setting
        // it here means it is always held even if GotFocus fires synchronously
        // inside base.OnPointerPressed before we return to this method body).
        _scrollLock = _parentSv?.Offset ?? default;

        base.OnPointerPressed(e);   // may auto-focus on left-click → OnGotFocus fires
        Focus();                    // ensure focus for keyboard input (right-click, etc.)

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            // The byte the context menu's block options act on (-1 when right-clicking outside the bytes).
            _menuByte          = hit;
            _menuColumn        = column;
            _menuFromPointer   = true;
        }

        if (hit < 0) return;

        if (props.IsLeftButtonPressed)
        {
            DropCompletedBlock();

            // Shift+click extends the existing selection from its anchor; the cursor stays there.
            bool extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _selStart >= 0;
            if (!extend)
            {
                _selStart    = hit;
                CursorOffset = hit;
            }
            _selEnd    = hit;
            _selColumn = column;

            // Capture so the drag keeps receiving moves (and its release) outside the control.
            e.Pointer.Capture(this);
            _isDragging    = true;
            _lastDragPoint = e.GetPosition(this);
            UpdateSelectionInfo();
            InvalidateVisual();
        }
        else
        {
            CursorOffset = hit;
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        EnsureMetrics();

        // Hover label
        var label = ShowHighlights ? HitTestHighlight(e.GetPosition(this)) : null;
        if (label != _lastLabel)
        {
            _lastLabel = label;
            UpdateStatusLabel();
        }

        // Drag selection — also check button state in case release happened outside the control
        if (!_isDragging) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Pointer.Capture(null);
            StopDrag();
            return;
        }

        _lastDragPoint = e.GetPosition(this);
        ExtendDragTo(_lastDragPoint);
        UpdateAutoScroll(_parentSv is null ? 0 : DistanceOutsideViewport(e.GetPosition(_parentSv).Y));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDragging) e.Pointer.Capture(null);
        StopDrag();
        UpdateSelectionInfo();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        StopDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        // The drag carries on outside the control (the pointer is captured); only the hover label goes.
        _lastLabel = null;
        UpdateStatusLabel();
    }

    // ── Drag selection and auto-scroll ────────────────────────────────────────

    private Point           _lastDragPoint;   // last pointer position during a drag, in this control's coordinates
    private double          _autoScrollDistance;
    private DispatcherTimer? _autoScrollTimer;

    private void ExtendDragTo(Point pos)
    {
        var data = Data;
        if (data is not { Length: > 0 } || _cw <= 0 || _lh <= 0) return;
        int hit = HexLayout.NearestByte(pos.X / _cw, pos.Y / _lh, data.Length, _selColumn);
        if (hit < 0 || hit == _selEnd) return;
        _selEnd = hit;
        UpdateSelectionInfo();
        InvalidateVisual();
    }

    private void StopDrag()
    {
        _isDragging = false;
        UpdateAutoScroll(0);
    }

    /// <summary>How far <paramref name="y"/> (relative to the parent ScrollViewer) is above its
    /// viewport (negative) or below it (positive); 0 inside it.</summary>
    private double DistanceOutsideViewport(double y)
    {
        double height = _parentSv?.Viewport.Height ?? 0;
        return y < 0 ? y : y > height ? y - height : 0;
    }

    /// <summary>Scrolls while a drag is held above or below the viewport, faster the further out it is.</summary>
    private void UpdateAutoScroll(double distance)
    {
        _autoScrollDistance = distance;
        if (distance == 0)
        {
            _autoScrollTimer?.Stop();
            return;
        }
        if (_autoScrollTimer is null)
        {
            _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _autoScrollTimer.Tick += (_, _) => AutoScrollStep();
        }
        if (!_autoScrollTimer.IsEnabled) _autoScrollTimer.Start();
    }

    private void AutoScrollStep()
    {
        if (!_isDragging || _autoScrollDistance == 0 || _parentSv is null || _lh <= 0)
        {
            _autoScrollTimer?.Stop();
            return;
        }
        int lines = Math.Min(20, 1 + (int)(Math.Abs(_autoScrollDistance) / _lh));
        double moved = ScrollVerticallyTo(_parentSv.Offset.Y + Math.Sign(_autoScrollDistance) * lines * _lh);
        // The pointer hasn't moved on screen, so it is now over content `moved` further along.
        _lastDragPoint = new Point(_lastDragPoint.X, _lastDragPoint.Y + moved);
        ExtendDragTo(_lastDragPoint);
    }

    // ── Keyboard ──────────────────────────────────────────────────────────────

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await CopySelectionAsync(_selColumn);
            return;
        }

        if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            int delta = e.Key switch
            {
                Key.Left  => -1,
                Key.Right => 1,
                Key.Up    => -BytesPerRow,
                Key.Down  => BytesPerRow,
                _         => 0,
            };
            if (delta != 0 && MoveSelectionEnd(delta, extend: e.KeyModifiers == KeyModifiers.Shift))
                e.Handled = true;
        }
    }

    /// <summary>
    /// Moves the cursor by <paramref name="delta"/> bytes, or with <paramref name="extend"/> moves the
    /// selection's free end and keeps its anchor. Up and Down at the first or last row stay put.
    /// Returns false when there is no cursor to move.
    /// </summary>
    private bool MoveSelectionEnd(int delta, bool extend)
    {
        var data = Data;
        if (data is not { Length: > 0 } || _selEnd < 0) return false;

        int target = _selEnd + delta;
        if (Math.Abs(delta) == BytesPerRow && (target < 0 || target >= data.Length)) return true;
        target = Math.Clamp(target, 0, data.Length - 1);

        DropCompletedBlock();
        if (extend)
        {
            _selEnd = target;
        }
        else
        {
            _selStart    = target;
            _selEnd      = target;
            CursorOffset = target;
        }
        UpdateSelectionInfo();
        EnsureByteVisible(target);
        InvalidateVisual();
        return true;
    }

    // ── Copy ──────────────────────────────────────────────────────────────────

    /// <summary>Copies the selected bytes (or the byte at the cursor) to the clipboard, as hex pairs or
    /// as the text column shows them.</summary>
    public async Task CopySelectionAsync(HexColumn format)
    {
        var data = Data;
        if (data is not { Length: > 0 } || _selStart < 0 || _selEnd < 0) return;

        int lo = Math.Clamp(Math.Min(_selStart, _selEnd), 0, data.Length - 1);
        int hi = Math.Clamp(Math.Max(_selStart, _selEnd), 0, data.Length - 1);
        var bytes = data.AsSpan(lo, hi - lo + 1);
        string text = format == HexColumn.Text ? HexLayout.FormatText(bytes) : HexLayout.FormatHex(bytes);

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(text);
    }

    // ── Block marking and the shared context menu ─────────────────────────────

    private readonly HexBlock _block = new();
    private int       _menuByte = -1;      // byte the open menu acts on
    private HexColumn _menuColumn;
    private bool      _menuFromPointer;    // false when the menu was opened from the keyboard
    private ContextMenu? _sharedMenu;
    private MenuItem? _miCopyHex, _miCopyText, _miSetStart, _miSetEnd, _miClearBlock;

    private static string FormatOffset(int offset) => $"0x{offset:X4} ({offset})";

    /// <summary>Adds the shared items to this view's context menu, creating one if the view has none.
    /// Items the view declares itself (such as the Pages view's decode and annotate) stay above them.</summary>
    private void EnsureContextMenu()
    {
        var menu = ContextMenu;
        if (menu is null)
        {
            menu = new ContextMenu();
            ContextMenu = menu;
        }
        if (ReferenceEquals(menu, _sharedMenu)) return;
        _sharedMenu = menu;

        _miCopyHex    = new MenuItem { Header = "Copy as hex" };
        _miCopyText   = new MenuItem { Header = "Copy as text" };
        _miSetStart   = new MenuItem { Header = "Set block start" };
        _miSetEnd     = new MenuItem { Header = "Set block end" };
        _miClearBlock = new MenuItem { Header = "Clear block" };

        _miCopyHex.Click    += async (_, _) => await CopySelectionAsync(HexColumn.Hex);
        _miCopyText.Click   += async (_, _) => await CopySelectionAsync(HexColumn.Text);
        _miSetStart.Click   += (_, _) => SetBlockEnd(isStart: true);
        _miSetEnd.Click     += (_, _) => SetBlockEnd(isStart: false);
        _miClearBlock.Click += (_, _) => ClearBlock();

        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(_miCopyHex);
        menu.Items.Add(_miCopyText);
        menu.Items.Add(new Separator());
        menu.Items.Add(_miSetStart);
        menu.Items.Add(_miSetEnd);
        menu.Items.Add(_miClearBlock);

        menu.Opening += (_, _) => OnContextMenuOpening();
        menu.Closed  += (_, _) => _menuFromPointer = false;
    }

    private void OnContextMenuOpening()
    {
        // Opened from the keyboard (Menu key, Shift+F10): act on the cursor instead.
        if (!_menuFromPointer)
        {
            _menuByte   = _selEnd;
            _menuColumn = _selColumn;
        }

        bool onByte       = _menuByte >= 0 && Data is { } data && _menuByte < data.Length;
        bool hasSelection = _selStart >= 0 && _selEnd >= 0;

        _miCopyHex!.IsEnabled  = hasSelection;
        _miCopyText!.IsEnabled = hasSelection;
        _miSetStart!.IsEnabled = onByte;
        _miSetEnd!.IsEnabled   = onByte;
        _miClearBlock!.IsEnabled = !_block.IsEmpty;

        // Name the end already set on the item that completes the block.
        _miSetStart.Header = _block.Pending is { } end && !_block.PendingIsStart
            ? $"Set block start (end at {FormatOffset(end)})" : "Set block start";
        _miSetEnd!.Header = _block.Pending is { } start && _block.PendingIsStart
            ? $"Set block end (start at {FormatOffset(start)})" : "Set block end";
    }

    private void SetBlockEnd(bool isStart)
    {
        if (Data is not { } data || _menuByte < 0 || _menuByte >= data.Length) return;
        if (isStart) _block.SetStart(_menuByte);
        else         _block.SetEnd(_menuByte);

        if (_block is { Start: { } lo, End: { } hi })
        {
            // Both ends set: the block becomes the selection, both end bytes included.
            _selStart    = lo;
            _selEnd      = hi;
            _selColumn   = _menuColumn;
            CursorOffset = lo;
            UpdateSelectionInfo();
        }
        UpdateStatusLabel();
        InvalidateVisual();
    }

    private void ClearBlock()
    {
        if (_block is { Start: { } lo, End: { } hi }
            && Math.Min(_selStart, _selEnd) == lo && Math.Max(_selStart, _selEnd) == hi)
        {
            // The selection is still the block: collapse it to a cursor at the block's start.
            _selStart = _selEnd = lo;
            UpdateSelectionInfo();
        }
        _block.Clear();
        UpdateStatusLabel();
        InvalidateVisual();
    }

    /// <summary>A new selection replaces a complete block; an end still waiting for its other end is
    /// kept, so the user can click, scroll or use Go before setting it.</summary>
    private void DropCompletedBlock()
    {
        if (_block.IsComplete) _block.Clear();
    }

    private void UpdateStatusLabel()
    {
        string? pending = _block.Pending is { } p
            ? $"Block {(_block.PendingIsStart ? "start" : "end")} at {FormatOffset(p)}: right-click a byte to set the {(_block.PendingIsStart ? "end" : "start")}"
            : null;
        HoveredLabel = _lastLabel ?? pending;
    }

    // ── Hit testing ───────────────────────────────────────────────────────────

    private int HitTestByte(Point pos, out HexColumn column)
    {
        column = HexColumn.Hex;
        var data = Data;
        if (data is not { Length: > 0 } || _cw <= 0 || _lh <= 0) return -1;
        return HexLayout.HitTest(pos.X / _cw, pos.Y / _lh, data.Length, out column);
    }

    private string? HitTestHighlight(Point pos)
    {
        var data       = Data;
        var highlights = Highlights;
        if (data is not { Length: > 0 } || highlights is not { Count: > 0 }) return null;

        int row = (int)(pos.Y / _lh);
        if (row < 0) return null;

        int rowStart = row * BytesPerRow;
        int rowLen   = Math.Min(BytesPerRow, data.Length - rowStart);
        if (rowStart >= data.Length) return null;

        double rowY = row * _lh;
        if (pos.Y < rowY || pos.Y >= rowY + _lh) return null;

        foreach (var h in highlights)
        {
            if (h.Label is null) continue;

            int absStart = Math.Max(h.Offset, rowStart);
            int absEnd   = Math.Min(h.Offset + h.Length, rowStart + rowLen);
            if (absStart >= absEnd) continue;

            int lo = absStart - rowStart;
            int hi = absEnd   - rowStart - 1;

            double hexX1 = (ColHex + lo * 3 + (lo >= 8 ? 1 : 0)) * _cw;
            double hexX2 = (ColHex + hi * 3 + (hi >= 8 ? 1 : 0) + 3) * _cw;
            if (pos.X >= hexX1 && pos.X < hexX2) return h.Label;

            double ascX1 = (ColAscii + lo) * _cw;
            double ascX2 = (ColAscii + hi + 1) * _cw;
            if (pos.X >= ascX1 && pos.X < ascX2) return h.Label;
        }

        return null;
    }

    // ── Render ────────────────────────────────────────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        EnsureMetrics();
        var data = Data;
        if (data is not { Length: > 0 }) return;

        var  highlights  = Highlights;
        bool decOffsets  = UseDecimalOffsets;
        int  rows        = (data.Length + BytesPerRow - 1) / BytesPerRow;
        var  sb          = new StringBuilder(TotalCols + 4);

        bool hasSelection = _selStart >= 0 && _selEnd >= 0;
        int  selMin       = hasSelection ? Math.Min(_selStart, _selEnd) : -1;
        int  selMax       = hasSelection ? Math.Max(_selStart, _selEnd) : -1;
        bool isCursor     = hasSelection && _selStart == _selEnd;

        var selBrush    = new SolidColorBrush(Color.FromRgb(51, 102, 153), 0.70);
        var cursorFill  = new SolidColorBrush(Color.FromRgb(255, 200, 0));
        var cursorText  = Brushes.Black;
        int pendingBlock = _block.Pending ?? -1;
        var blockPen    = new Pen(new SolidColorBrush(Color.FromRgb(80, 220, 120)), 1.5);

        for (int row = 0; row < rows; row++)
        {
            int    rowStart = row * BytesPerRow;
            int    rowLen   = Math.Min(BytesPerRow, data.Length - rowStart);
            double y        = row * _lh;

            // ── 1. Highlight backgrounds ──────────────────────────────────────
            if (ShowHighlights && highlights is { Count: > 0 })
            {
                foreach (var h in highlights)
                {
                    int absStart = Math.Max(h.Offset, rowStart);
                    int absEnd   = Math.Min(h.Offset + h.Length, rowStart + rowLen);
                    if (absStart >= absEnd) continue;

                    int lo = absStart - rowStart;
                    int hi = absEnd   - rowStart - 1;

                    var brush = new SolidColorBrush(h.Colour, 0.40);

                    double hexX1 = (ColHex + lo * 3 + (lo >= 8 ? 1 : 0)) * _cw;
                    double hexX2 = (ColHex + hi * 3 + (hi >= 8 ? 1 : 0) + 3) * _cw;
                    ctx.FillRectangle(brush, new Rect(hexX1, y, hexX2 - hexX1, _lh));

                    double ascX1 = (ColAscii + lo) * _cw;
                    double ascX2 = (ColAscii + hi + 1) * _cw;
                    ctx.FillRectangle(brush, new Rect(ascX1, y, ascX2 - ascX1, _lh));
                }
            }

            // ── 2. Selection background ───────────────────────────────────────
            if (hasSelection && !isCursor)
            {
                int absStart = Math.Max(selMin, rowStart);
                int absEnd   = Math.Min(selMax + 1, rowStart + rowLen);
                if (absStart < absEnd)
                {
                    int lo = absStart - rowStart;
                    int hi = absEnd   - rowStart - 1;

                    double hexX1 = (ColHex + lo * 3 + (lo >= 8 ? 1 : 0)) * _cw;
                    double hexX2 = (ColHex + hi * 3 + (hi >= 8 ? 1 : 0) + 3) * _cw;
                    ctx.FillRectangle(selBrush, new Rect(hexX1, y, hexX2 - hexX1, _lh));

                    double ascX1 = (ColAscii + lo) * _cw;
                    double ascX2 = (ColAscii + hi + 1) * _cw;
                    ctx.FillRectangle(selBrush, new Rect(ascX1, y, ascX2 - ascX1, _lh));
                }
            }

            // ── 3. Row text ───────────────────────────────────────────────────
            sb.Clear();

            if (decOffsets)
                sb.Append($"{rowStart:D5} ");
            else
                sb.Append($"{rowStart:X4}  ");

            for (int i = 0; i < BytesPerRow; i++)
            {
                sb.Append(i < rowLen ? $"{data[rowStart + i]:X2} " : "   ");
                if (i == 7) sb.Append(' ');
            }

            sb.Append(" |");
            for (int i = 0; i < rowLen; i++)
                sb.Append(HexLayout.Printable(data[rowStart + i]));
            sb.Append('|');

            var ft = new FormattedText(sb.ToString(), CultureInfo.InvariantCulture,
                                       FlowDirection.LeftToRight, Mono, Em, Brushes.White);
            ctx.DrawText(ft, new Point(0, y));

            // ── 4. Cursor ─────────────────────────────────────────────────────
            if (isCursor && _selStart >= rowStart && _selStart < rowStart + rowLen)
            {
                int  byteInRow = _selStart - rowStart;
                byte b         = data[_selStart];

                double hexX = (ColHex + byteInRow * 3 + (byteInRow >= 8 ? 1 : 0)) * _cw;
                ctx.FillRectangle(cursorFill, new Rect(hexX, y, 2 * _cw, _lh));
                ctx.DrawText(new FormattedText($"{b:X2}", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, Mono, Em, cursorText), new Point(hexX, y));

                double ascX = (ColAscii + byteInRow) * _cw;
                ctx.FillRectangle(cursorFill, new Rect(ascX, y, _cw, _lh));
                ctx.DrawText(new FormattedText(HexLayout.Printable(b).ToString(),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, Em, cursorText),
                    new Point(ascX, y));
            }

            // ── 5. Block end waiting for the other end ────────────────────────
            if (pendingBlock >= rowStart && pendingBlock < rowStart + rowLen)
            {
                int byteInRow = pendingBlock - rowStart;
                double hexX = (ColHex + byteInRow * 3 + (byteInRow >= 8 ? 1 : 0)) * _cw;
                double ascX = (ColAscii + byteInRow) * _cw;
                ctx.DrawRectangle(null, blockPen, new Rect(hexX - 1, y, 2 * _cw + 2, _lh).Deflate(0.75));
                ctx.DrawRectangle(null, blockPen, new Rect(ascX, y, _cw, _lh).Deflate(0.75));
            }
        }
    }
}
