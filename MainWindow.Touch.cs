using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ArchiveViewer.Controls;

namespace ArchiveViewer;

// タッチモード: iPad等にPC画面をミラーリングして指で操作するための表示（タグ閲覧/タグ動画専用）。
// できることは「見る・ファイル/ページ/再生位置を送る・プリセットやタグを付ける」に絞り、検索・文字入力・
// ファイル操作・各種管理はPCモードで行う前提にしている。
//
// 方針:
// - FullHDを8インチ級の画面に縮小表示すると既存のボタンは2mm弱になるので、タッチ用の部品は約3倍に拡大する。
//   サイドバーはコード内で文字サイズを多数固定しているため、個別に書き換えずパネルごとLayoutTransformで拡大する。
// - 動画は別ウィンドウ(HWND)描画でWPFの部品を上に重ねられないため、タグパネルは重ねずに列幅で押し出す。
// - ミラーリングソフトが指の操作を「本物のタッチ」と「マウス操作」のどちらで届けてもよいように、操作は
//   タップ（左クリック）とドラッグだけで完結させ、スクロールは両方の経路（PanningMode／ドラッグ）を用意する。
public partial class MainWindow
{
    private bool _touchMode;
    /// <summary>タッチ用部品の表示倍率。0以下なら画面のDPIから自動で決める。</summary>
    private double _touchScale;
    // 左のタグパネルと右の一覧パネルは、どちらも画面の半分近くを使うので同時には開かない
    private bool _touchTagPanelOpen;
    private bool _touchListPanelOpen;
    private bool _touchViewerBarVisible = true;
    private WindowState _windowStateBeforeTouch = WindowState.Normal;
    private readonly ScaleTransform _touchScaleTransform = new(1, 1);

    /// <summary>
    /// 自動倍率の基準。ウィンドウの幅を「拡大前の幅でこれだけ」に見せる倍率にする（FullHD・表示倍率100%なら3倍）。
    /// ミラーリングではPC画面の幅がそのままiPadの幅になるので、PCの解像度やWindowsの表示倍率が違っても
    /// iPad上のボタンの実寸（8.3インチで約8mm）が同じになる。
    /// </summary>
    private const double TouchAutoLogicalWidth = 640;
    private const double TouchScaleMin = 1.5;
    private const double TouchScaleMax = 5.0;
    private const double TouchScaleStep = 0.25;
    /// <summary>タグパネルの幅（拡大前）。PCモードの左サイドバーの既定幅と同じ。</summary>
    private const double TouchPanelLogicalWidth = 300;
    /// <summary>これ以下の移動ならタップとみなす（指のぶれの許容量）。</summary>
    private const double TouchTapSlop = 24;
    /// <summary>これを超えて動いたらドラッグスクロールを始める。</summary>
    private const double TouchDragStart = 14;
    /// <summary>1枚表示で横スワイプをページ送りとみなす最小の移動量。</summary>
    private const double TouchSwipeMin = 80;
    /// <summary>
    /// 1枚表示で画面の右側タップ＝次のページにするか。false（既定）＝左側が次（右から左へ読む本の向き）。
    /// スワイプと下部のページ位置バーも同じ向きに揃える（falseなら右端が先頭ページ）。タグパネルから切り替えられる。
    /// </summary>
    private bool _touchNextOnRight;

    private double EffectiveTouchScale
    {
        get
        {
            if (_touchScale > 0) return Math.Clamp(_touchScale, TouchScaleMin, TouchScaleMax);
            double auto = Math.Round(ActualWidth / TouchAutoLogicalWidth / TouchScaleStep) * TouchScaleStep;
            return Math.Clamp(auto, TouchScaleMin, TouchScaleMax);
        }
    }

    /// <summary>動画のシークバー。PCモードとタッチモードで描く先が違うだけで、描画とシーク処理は共通。</summary>
    private Canvas ActiveSeekCanvas => _touchMode ? TouchSeekBarCanvas : SeekBarCanvas;

    /// <summary>起動時に1度だけ呼ぶ。イベントの接続だけで、タッチモードに入るまで見た目・挙動には影響しない。</summary>
    private void InitTouchMode()
    {
        TouchBarContent.LayoutTransform = _touchScaleTransform;
        TouchViewerBarContent.LayoutTransform = _touchScaleTransform;
        TouchVideoBarContent.LayoutTransform = _touchScaleTransform;

        AttachTouchDragScroll(GridScroller);
        AttachTouchDragScroll(SidebarScroller);
        // 本物のタッチで端までスクロールしたとき、ウィンドウ全体が揺れる既定の演出を止める
        GridScroller.ManipulationBoundaryFeedback += (_, e) => e.Handled = true;
        SidebarScroller.ManipulationBoundaryFeedback += (_, e) => e.Handled = true;

        GridScroller.PreviewMouseLeftButtonDown += TouchGrid_Down;
        GridScroller.PreviewMouseLeftButtonUp += TouchGrid_Up;

        foreach (var list in new[] { TagFileListPanel, TagVideoFileListPanel })
        {
            list.PreviewMouseLeftButtonDown += TouchList_Down;
            list.PreviewMouseLeftButtonUp += TouchList_Up;
            // 右クリックメニュー（一括操作）はPCモード専用。長押しで拡大されない小さなメニューが出ないようにする
            list.ContextMenuOpening += (_, e) => { if (_touchMode) e.Handled = true; };
        }

        // 1枚表示の下部バーの余白を押しても、下の画像のタップ（ページ送り）として扱わせない
        TouchViewerBar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        TouchViewerBar.MouseLeftButtonUp += (_, e) => e.Handled = true;

        // ページ位置は既存のViewerSliderが持っているので、その変化に合わせてタッチ用のバーを描き直す
        ViewerSlider.ValueChanged += (_, _) => UpdateTouchViewerSeek();
        DependencyPropertyDescriptor.FromProperty(RangeBase.MaximumProperty, typeof(Slider))
            .AddValueChanged(ViewerSlider, (_, _) => UpdateTouchViewerSeek());

        // 自動倍率とタグパネルの幅はウィンドウ幅から決めているので、ウィンドウの大きさが変わったら計算し直す
        SizeChanged += (_, _) =>
        {
            if (!_touchMode) return;
            double before = _touchScaleTransform.ScaleX;
            ApplyTouchLayout();
            // パネル内の「表示サイズ（○%）」の表示を新しい倍率に合わせる
            if (_touchScaleTransform.ScaleX != before) RebuildSidebar();
        };
    }

    // ======== 切り替え ========

    private void BtnTouchMode_Click(object sender, RoutedEventArgs e)
    {
        SetTouchMode(true);
        SaveStateOnly();
    }

    private void BtnTouchExit_Click(object sender, RoutedEventArgs e)
    {
        SetTouchMode(false);
        SaveStateOnly();
    }

    private void SetTouchMode(bool on)
    {
        if (_touchMode == on) return;

        if (on)
        {
            // タッチモードはタグ閲覧/タグ動画専用。他のモードにいたらタグ閲覧へ移る
            if (_mode != "tag" && _mode != "tagvideo")
            {
                SwitchMode("tag");
                if (_mode != "tag") return; // 抽出リストの確認で切り替えを取り消された
            }
            if (_videoTheaterMode) ToggleVideoTheaterMode();

            _touchMode = true;
            _touchTagPanelOpen = false;
            _touchListPanelOpen = false;
            _windowStateBeforeTouch = WindowState;
            WindowState = WindowState.Maximized;
            ApplyTouchLayout();
            UpdateTouchModeButtons();
            RebuildSidebar();
        }
        else
        {
            _touchMode = false;
            RestorePcLayout();
            RebuildSidebar();
            WindowState = _windowStateBeforeTouch;
        }
    }

    private void UpdateTouchModeButtons()
    {
        BtnTouchModeTag.IsChecked = _mode == "tag";
        BtnTouchModeTagVideo.IsChecked = _mode == "tagvideo";
    }

    /// <summary>
    /// タッチモードの画面構成を適用する。モード切替や1枚表示の開閉など、既存の処理がヘッダーやサイドバーの
    /// 大きさを書き換えた後に呼び直して、タッチモードの構成へ戻す。
    /// </summary>
    private void ApplyTouchLayout()
    {
        if (!_touchMode) return;

        double scale = EffectiveTouchScale;
        _touchScaleTransform.ScaleX = _touchScaleTransform.ScaleY = scale;
        LeftSidebarRoot.LayoutTransform = _touchScaleTransform;
        RightSidebarRoot.LayoutTransform = _touchScaleTransform;

        // ヘッダーの代わりにタッチバーを出す。ステータスバーは縮小表示では読めないので畳む
        HeaderBar.Visibility = Visibility.Collapsed;
        UpdateTouchViewerBars();
        HeaderRow.Height = GridLength.Auto; // タッチバーを畳むと行の高さも0になる
        StatusRow.Height = new GridLength(0);
        StatusBarBorder.Visibility = Visibility.Collapsed;
        // 1枚表示がヘッダーの高さぶんサイドバーをずらしている分を打ち消す（タッチバーは出たままなので不要）
        LeftSidebar.Margin = new Thickness(12);
        RightSidebar.Padding = new Thickness(0);

        // 左サイドバー＝タグパネル。閉じている間は幅0にして中央を全幅で使う
        LeftSidebarCol.MinWidth = 0;
        LeftSidebarCol.MaxWidth = double.PositiveInfinity;
        double panelWidth = Math.Min(TouchPanelLogicalWidth * scale, ActualWidth * 0.5);
        LeftSidebarCol.Width = new GridLength(_touchTagPanelOpen ? panelWidth : 0);
        LeftSidebarBorder.Visibility = _touchTagPanelOpen ? Visibility.Visible : Visibility.Collapsed;
        LeftSidebarSplitter.Visibility = Visibility.Collapsed;
        BtnTouchTagPanel.IsChecked = _touchTagPanelOpen;

        // 右サイドバー＝一覧パネル。検索条件の入力欄は隠し、ファイル一覧だけを出す
        RightSidebarCol.MinWidth = 0;
        RightSidebarCol.MaxWidth = double.PositiveInfinity;
        RightSidebarCol.Width = new GridLength(_touchListPanelOpen ? panelWidth : 0);
        RightSidebarSplitterCol.Width = new GridLength(0);
        RightSidebar.Visibility = _touchListPanelOpen ? Visibility.Visible : Visibility.Collapsed;
        BtnTouchListPanel.IsChecked = _touchListPanelOpen;
        SetTouchListChrome(touch: true);

        ViewerBottomBar.Visibility = Visibility.Collapsed;
        VideoControlsBar.Visibility = Visibility.Collapsed;
        TouchVideoBar.Visibility = Visibility.Visible;

        GridScroller.PanningMode = PanningMode.VerticalOnly;
        SidebarScroller.PanningMode = PanningMode.VerticalOnly;
    }

    /// <summary>タッチモードで書き換えた画面構成を、今のモード・1枚表示の状態に合ったPCモードの構成へ戻す。</summary>
    private void RestorePcLayout()
    {
        LeftSidebarRoot.LayoutTransform = null;
        RightSidebarRoot.LayoutTransform = null;
        SetTouchListChrome(touch: false);

        TouchBar.Visibility = Visibility.Collapsed;
        StatusRow.Height = new GridLength(30);
        StatusBarBorder.Visibility = Visibility.Visible;
        if (_viewerOpen)
        {
            // 1枚表示中はヘッダーを隠してその分サイドバーを下げる（OpenViewerと同じ状態）
            HeaderBar.Visibility = Visibility.Collapsed;
            HeaderRow.Height = new GridLength(0);
            LeftSidebar.Margin = new Thickness(12, 12 + 56, 12, 12);
            RightSidebar.Padding = new Thickness(0, 56, 0, 0);
        }
        else
        {
            HeaderBar.Visibility = Visibility.Visible;
            HeaderRow.Height = new GridLength(56);
            LeftSidebar.Margin = new Thickness(12);
            RightSidebar.Padding = new Thickness(0);
        }

        LeftSidebarCol.MinWidth = 180;
        LeftSidebarCol.MaxWidth = 900;
        LeftSidebarCol.Width = new GridLength(_leftSidebarWidth);
        LeftSidebarBorder.Visibility = Visibility.Visible;
        LeftSidebarSplitter.Visibility = Visibility.Visible;

        bool showRightSidebar = _mode == "extract" || _mode == "tag" || _mode == "tagvideo";
        RightSidebarCol.MinWidth = 200;
        RightSidebarCol.MaxWidth = 900;
        RightSidebarCol.Width = showRightSidebar ? new GridLength(_rightSidebarWidth) : new GridLength(0);
        RightSidebarSplitterCol.Width = showRightSidebar ? new GridLength(6) : new GridLength(0);
        RightSidebar.Visibility = showRightSidebar ? Visibility.Visible : Visibility.Collapsed;

        ViewerBottomBar.Visibility = Visibility.Visible;
        TouchViewerBar.Visibility = Visibility.Collapsed;
        VideoControlsBar.Visibility = Visibility.Visible;
        TouchVideoBar.Visibility = Visibility.Collapsed;

        GridScroller.PanningMode = PanningMode.None;
        SidebarScroller.PanningMode = PanningMode.None;
    }

    // ======== タッチバー ========

    private void BtnTouchTagPanel_Click(object sender, RoutedEventArgs e)
    {
        _touchTagPanelOpen = !_touchTagPanelOpen;
        if (_touchTagPanelOpen) _touchListPanelOpen = false;
        ApplyTouchLayout();
    }

    private void BtnTouchListPanel_Click(object sender, RoutedEventArgs e)
    {
        _touchListPanelOpen = !_touchListPanelOpen;
        if (_touchListPanelOpen) _touchTagPanelOpen = false;
        ApplyTouchLayout();
        if (!_touchListPanelOpen) return;

        // 開いたときは今開いているファイルの行を選択して見える位置へ送る（「☑ 現在のファイルを選択」と同じ動作）。
        // 列幅を変えた直後なので、レイアウトが済んでから行う
        Dispatcher.BeginInvoke(() =>
        {
            if (_mode == "tagvideo") BtnSelectCurrentTagVideoFile_Click(this, new RoutedEventArgs());
            else BtnSelectCurrentTagFile_Click(this, new RoutedEventArgs());
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void BtnTouchRandom_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == "tagvideo") OpenRandomFromActiveTagVideoFolders();
        else OpenRandomFromActiveTagFolders();
    }

    // ======== タグパネル ========

    /// <summary>タッチモードの左パネル（スクロール部分）。タグ付けに必要なものだけを並べる。</summary>
    private void BuildTouchSidebar()
    {
        BuildTagPresetQuickPane();
        AddSidebarSeparator();

        if (CurrentTagFilePath != null)
        {
            BuildInlineTagCheckboxArea();
            AddSidebarSeparator();
        }
        else
        {
            AddSidebarText("ファイルを開くとタグを付けられます", fontSize: 12);
        }

        if (_mode == "tag")
        {
            BuildThumbSizeSelector();
            AddSidebarSeparator();
        }

        BuildTouchScaleSelector();
        if (_mode == "tag") BuildTouchPageDirectionSelector();

        // 一覧パネルの中身と件数表示の更新。PCモードでは各モードのサイドバー構築の最後に行っている処理で、
        // 検索や🎲の結果を一覧へ反映するのに必要
        if (_mode == "tagvideo") RebuildTagVideoFileListPanel();
        else RebuildTagFileListPanel();
    }

    /// <summary>タッチ用部品の表示倍率の調整。画面や指に合わなければここで変える。</summary>
    private void BuildTouchScaleSelector()
    {
        AddSidebarLabel($"表示サイズ（{EffectiveTouchScale * 100:0}%）");
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        void AddButton(string text, Action onClick)
        {
            var btn = CreateSidebarButton(text, () =>
            {
                onClick();
                SaveStateOnly();
                ApplyTouchLayout();
                RebuildSidebar();
            });
            btn.Padding = new Thickness(14, 4, 14, 4);
            row.Children.Add(btn);
        }

        AddButton("－", () => _touchScale = Math.Max(TouchScaleMin, EffectiveTouchScale - TouchScaleStep));
        AddButton("＋", () => _touchScale = Math.Min(TouchScaleMax, EffectiveTouchScale + TouchScaleStep));
        AddButton("自動", () => _touchScale = 0);
        LeftSidebar.Children.Add(row);
    }

    /// <summary>1枚表示のめくり方向（タップ・スワイプ・ページ位置バーの向き）の切替。今の向きに✓を付ける。</summary>
    private void BuildTouchPageDirectionSelector()
    {
        AddSidebarLabel("めくり方向");
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        void AddButton(string text, bool nextOnRight)
        {
            var btn = CreateSidebarButton((_touchNextOnRight == nextOnRight ? "✓ " : "") + text, () =>
            {
                if (_touchNextOnRight == nextOnRight) return;
                _touchNextOnRight = nextOnRight;
                SaveStateOnly();
                UpdateTouchViewerSeek();
                RebuildSidebar();
            });
            btn.Padding = new Thickness(14, 4, 14, 4);
            row.Children.Add(btn);
        }

        AddButton("← 左が次", false);
        AddButton("右が次 →", true);
        LeftSidebar.Children.Add(row);
    }

    // ======== 一覧パネル ========

    private readonly HashSet<ScrollViewer> _touchDragScrollAttached = [];

    /// <summary>
    /// 右サイドバーをタッチ用（一覧だけ）とPC用（検索条件＋一覧＋一括操作）で切り替える。
    /// タッチ用では1タップで開くので単一選択にし、ドラッグでなめらかに送れるよう行単位ではなくピクセル単位でスクロールさせる。
    /// </summary>
    private void SetTouchListChrome(bool touch)
    {
        var pcOnly = touch ? Visibility.Collapsed : Visibility.Visible;
        foreach (var element in new UIElement[]
                 {
                     TagSearchTitle, TagSearchForm, TagSearchSeparator,
                     BtnOpenTopTagFile, BtnToggleTagWrap, BtnSelectCurrentTagFile,
                     TagVideoSearchTitle, TagVideoSearchForm, TagVideoSearchSeparator,
                     BtnOpenTopTagVideoFile, BtnToggleTagVideoWrap, BtnSelectCurrentTagVideoFile,
                 })
            element.Visibility = pcOnly;

        var touchOnly = touch ? Visibility.Visible : Visibility.Collapsed;
        TouchTagListButtons.Visibility = touchOnly;
        TouchTagVideoListButtons.Visibility = touchOnly;

        foreach (var list in new[] { TagFileListPanel, TagVideoFileListPanel })
        {
            list.SelectionMode = touch ? System.Windows.Controls.SelectionMode.Single : System.Windows.Controls.SelectionMode.Extended;
            VirtualizingPanel.SetScrollUnit(list, touch ? ScrollUnit.Pixel : ScrollUnit.Item);

            // 一覧の中のScrollViewerはテンプレートの適用後にしか取れないので、タッチモードに入るときに接続する
            if (touch)
            {
                list.ApplyTemplate();
                if (FindDescendant<ScrollViewer>(list) is { } scroller && _touchDragScrollAttached.Add(scroller))
                    AttachTouchDragScroll(scroller);
            }
        }
    }

    private System.Windows.Point _touchListDownPos;
    private double _touchListDownOffset;
    private bool _touchListDown;

    private void TouchList_Down(object sender, MouseButtonEventArgs e)
    {
        _touchListDown = _touchMode;
        if (!_touchListDown) return;
        _touchListDownPos = e.GetPosition(this);
        _touchListDownOffset = FindDescendant<ScrollViewer>((DependencyObject)sender)?.VerticalOffset ?? 0;
    }

    /// <summary>一覧の行を1タップで開く。サムネイルと同じく、指を離したときに動いていない場合だけ開く。</summary>
    private void TouchList_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_touchListDown) return;
        _touchListDown = false;
        if (!_touchMode || sender is not System.Windows.Controls.ListBox list) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _touchListDownPos.X) > TouchTapSlop || Math.Abs(pos.Y - _touchListDownPos.Y) > TouchTapSlop) return;
        double offset = FindDescendant<ScrollViewer>(list)?.VerticalOffset ?? 0;
        if (Math.Abs(offset - _touchListDownOffset) > 1) return;

        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject, list) is not { } item) return;
        int index = list.ItemContainerGenerator.IndexFromContainer(item);

        // 開くと一覧の表示も作り直されるので、ListBox自身のマウス処理が終わってから行う
        Dispatcher.BeginInvoke(() =>
        {
            if (list == TagVideoFileListPanel) OpenTagVideoFileFromList(index);
            else OpenTagFileFromList(index);
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ======== サムネイル一覧 ========

    private System.Windows.Point _touchGridDownPos;
    private double _touchGridDownOffset;
    private bool _touchGridDown;

    private void TouchGrid_Down(object sender, MouseButtonEventArgs e)
    {
        _touchGridDown = _touchMode && _mode == "tag" && !_viewerOpen;
        if (!_touchGridDown) return;
        _touchGridDownPos = e.GetPosition(this);
        _touchGridDownOffset = GridScroller.VerticalOffset;
    }

    /// <summary>
    /// サムネイルを1タップで1枚表示にする。押した瞬間に開くとスクロールの出だしでも開いてしまうので、
    /// 指を離したときに「動いていない・スクロールしていない」場合だけ開く。
    /// </summary>
    private void TouchGrid_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_touchGridDown) return;
        _touchGridDown = false;
        if (!_touchMode || _viewerOpen) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _touchGridDownPos.X) > TouchTapSlop || Math.Abs(pos.Y - _touchGridDownPos.Y) > TouchTapSlop) return;
        if (Math.Abs(GridScroller.VerticalOffset - _touchGridDownOffset) > 1) return;

        if (FindAncestor<ImageCard>(e.OriginalSource as DependencyObject) is { } card)
        {
            OpenViewer(card.Index);
            e.Handled = true;
        }
    }

    // ======== 1枚表示 ========

    private System.Windows.Point _touchViewerDownPos;
    private bool _touchViewerDown;
    private long _touchViewerLastCenterTap;   // 直前の中央タップの時刻（Environment.TickCount64）。0=なし
    private const int TouchDoubleTapMs = 400; // この間隔以内の中央タップ2回をダブルタップとする

    private void BtnTouchCloseViewer_Click(object sender, RoutedEventArgs e) => CloseViewer();

    private void TouchViewer_Down(MouseButtonEventArgs e)
    {
        _touchViewerDown = true;
        _touchViewerDownPos = e.GetPosition(ViewerOverlay);
        // 拡大中はドラッグで表示位置を動かす（PCモードと同じ）
        if (_viewerZoom > 1)
        {
            _viewerPanning = true;
            _viewerPanLast = _touchViewerDownPos;
            ViewerOverlay.CaptureMouse();
        }
    }

    /// <summary>
    /// 指を離した位置で操作を決める。ほぼ動いていなければタップで、画面の左右1/3はページ送り、中央は下部バーの
    /// 表示切替。中央のダブルタップは一覧へ戻る（拡大中は全体表示に戻すだけ。PCモードのダブルクリックと同じ）。
    /// 左右はページを続けて送るために連打するので、ダブルタップとしては扱わない。
    /// 全体表示中に横へ大きく動かしていればスワイプとしてページを送る。
    /// </summary>
    private void TouchViewer_Up(MouseButtonEventArgs e)
    {
        if (!_touchViewerDown) return;
        _touchViewerDown = false;

        var pos = e.GetPosition(ViewerOverlay);
        double dx = pos.X - _touchViewerDownPos.X;
        double dy = pos.Y - _touchViewerDownPos.Y;

        if (Math.Abs(dx) <= TouchTapSlop && Math.Abs(dy) <= TouchTapSlop)
        {
            double width = ViewerOverlay.ActualWidth;
            bool center = pos.X >= width / 3 && pos.X <= width * 2 / 3;
            long now = Environment.TickCount64;
            bool doubleTap = center && now - _touchViewerLastCenterTap <= TouchDoubleTapMs;
            _touchViewerLastCenterTap = center && !doubleTap ? now : 0;

            if (!center)
                TouchTurnPage((pos.X > width / 2) == _touchNextOnRight ? 1 : -1);
            else
            {
                // ダブルタップの2回目でも切り替えるので、1回目で変わったバーの表示は元に戻る
                _touchViewerBarVisible = !_touchViewerBarVisible;
                UpdateTouchViewerBars();
                if (doubleTap)
                {
                    if (_viewerZoom > 1) ResetViewerZoom();
                    else CloseViewer();
                }
            }
            return;
        }

        // 拡大中のドラッグは表示位置の移動に使うので、スワイプでのページ送りは全体表示のときだけ
        if (_viewerZoom <= 1 && Math.Abs(dx) >= TouchSwipeMin && Math.Abs(dx) > Math.Abs(dy) * 1.5)
            TouchTurnPage((dx < 0) == _touchNextOnRight ? 1 : -1);
    }

    private void TouchTurnPage(int delta) => ViewerNavigate(delta, keepZoom: true);

    /// <summary>
    /// 1枚表示中は上部のタッチバーと下部バーを一緒に出し入れする（中央タップで切替）。
    /// 1枚表示でないときは、操作の入口がなくならないよう上部のタッチバーは常に出す。
    /// </summary>
    private void UpdateTouchViewerBars()
    {
        TouchBar.Visibility = !_viewerOpen || _touchViewerBarVisible ? Visibility.Visible : Visibility.Collapsed;
        TouchViewerBar.Visibility = _touchViewerBarVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    // ページ位置バー。押した位置へ即移動し、そのままドラッグできる

    private bool _touchViewerSeekDragging;

    private void TouchViewerSeek_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewerOpen) return;
        _touchViewerSeekDragging = true;
        TouchViewerSeek.CaptureMouse();
        TouchViewerSeekTo(e.GetPosition(TouchViewerSeek).X);
        e.Handled = true;
    }

    private void TouchViewerSeek_MouseMove(object sender, MouseEventArgs e)
    {
        if (_touchViewerSeekDragging)
            TouchViewerSeekTo(e.GetPosition(TouchViewerSeek).X);
    }

    private void TouchViewerSeek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_touchViewerSeekDragging) return;
        TouchViewerSeek.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void TouchViewerSeek_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _touchViewerSeekDragging = false;
    }

    private void TouchViewerSeek_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTouchViewerSeek();

    private void TouchViewerSeekTo(double x)
    {
        double knob = TouchViewerSeekKnob.Width;
        double usable = TouchViewerSeek.ActualWidth - knob;
        if (usable <= 0) return;
        double fromLeft = Math.Clamp((x - knob / 2) / usable, 0, 1);
        double ratio = _touchNextOnRight ? fromLeft : 1 - fromLeft;
        double value = Math.Round(ViewerSlider.Minimum + ratio * (ViewerSlider.Maximum - ViewerSlider.Minimum));
        // ページの読み込みはViewerSliderの値変更（ViewerSlider_ValueChanged）に任せる
        if (value != ViewerSlider.Value)
            ViewerSlider.Value = value;
    }

    private void UpdateTouchViewerSeek()
    {
        double knob = TouchViewerSeekKnob.Width;
        double usable = TouchViewerSeek.ActualWidth - knob;
        if (usable <= 0) return;
        double range = ViewerSlider.Maximum - ViewerSlider.Minimum;
        double ratio = range > 0 ? Math.Clamp((ViewerSlider.Value - ViewerSlider.Minimum) / range, 0, 1) : 0;
        // 塗りは先頭ページ側の端からつまみまで。左が次の向きでは右端から左へ伸びる
        TouchViewerSeekKnob.Margin = new Thickness((_touchNextOnRight ? ratio : 1 - ratio) * usable, 0, 0, 0);
        TouchViewerSeekFill.HorizontalAlignment = _touchNextOnRight
            ? System.Windows.HorizontalAlignment.Left : System.Windows.HorizontalAlignment.Right;
        TouchViewerSeekFill.Width = ratio * usable + knob / 2;
    }

    // ======== スクロール ========

    /// <summary>
    /// 指のドラッグが「マウスの左ドラッグ」として届く場合に、その動きで縦スクロールさせる。
    /// 本物のタッチとして届く場合はScrollViewerのPanningModeが処理するので、ここでは何もしない。
    /// タッチモード中だけ働く。
    /// </summary>
    private void AttachTouchDragScroll(ScrollViewer scroller)
    {
        var startInWindow = new System.Windows.Point();
        double startY = 0, startOffset = 0;
        bool armed = false, dragging = false;

        scroller.PreviewMouseLeftButtonDown += (_, e) =>
        {
            armed = dragging = false;
            if (!_touchMode || e.StylusDevice != null) return;
            // スクロールバー・スライダー・入力欄の上で始めたドラッグは、その部品自身の操作に任せる
            var source = e.OriginalSource as DependencyObject;
            if (FindAncestor<RangeBase>(source, scroller) != null
                || FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(source, scroller) != null) return;

            startInWindow = e.GetPosition(this);
            startY = e.GetPosition(scroller).Y;
            startOffset = scroller.VerticalOffset;
            armed = true;
        };

        scroller.PreviewMouseMove += (_, e) =>
        {
            if (!armed) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                armed = false;
                if (dragging) scroller.ReleaseMouseCapture();
                return;
            }

            if (!dragging)
            {
                // 指のぶれでタップがスクロールに化けないよう、ある程度動くまでは始めない
                if (Math.Abs(e.GetPosition(this).Y - startInWindow.Y) < TouchDragStart) return;
                dragging = true;
                // ここでキャプチャを奪うと、押しかけていたボタンやチェックボックスは「押されなかった」扱いになる
                scroller.CaptureMouse();
            }
            scroller.ScrollToVerticalOffset(startOffset - (e.GetPosition(scroller).Y - startY));
            e.Handled = true;
        };

        scroller.PreviewMouseLeftButtonUp += (_, e) =>
        {
            armed = false;
            if (!dragging) return;
            scroller.ReleaseMouseCapture();
            e.Handled = true;
        };

        // 子要素（ボタン等）のキャプチャ解除もここへ伝わってくるので、自分が失ったときだけ終了扱いにする
        scroller.LostMouseCapture += (_, e) =>
        {
            if (e.OriginalSource == scroller) dragging = false;
        };
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? d, DependencyObject? stopAt = null) where T : DependencyObject
    {
        while (d != null && d != stopAt)
        {
            if (d is T found) return found;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
