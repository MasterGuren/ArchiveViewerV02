using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ArchiveViewer.Controls;
using ArchiveViewer.Dialogs;
using ArchiveViewer.Models;
using ArchiveViewer.Services;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace ArchiveViewer;

public partial class MainWindow : Window
{
    // --- State ---
    private AppConfig _config = null!;
    private string _mode = "browse";
    private string _tagDbMode = "demo";
    private List<string> _tagSourceFolders = [];
    private List<string> _tagDisabledFolders = [];
    private List<string> _tagFileList = [];
    private int _tagFileIndex = -1;
    private List<long> _tagSearchTagIds = [];
    private double _tagPickerDialogWidth = 1240;
    private double _tagPickerDialogHeight = 720;

    // Tag video mode (画像タグとは別のソースフォルダ・タグ語彙で動画をタグ付けする)
    private List<string> _tagVideoSourceFolders = [];
    private List<string> _tagVideoDisabledFolders = [];
    private List<string> _tagVideoFileList = [];
    private int _tagVideoFileIndex = -1;
    private List<long> _tagVideoSearchTagIds = [];
    private CancellationTokenSource? _tagVideoListCts;

    // 左ペインのタグ一覧（チェックボックス）の並び順トグル。タグ閲覧/タグ動画で共通。
    // "default"(通常順) / "usage"(件数順) / "name"(名前昇順)
    private string _tagChecklistSort = "default";

    // 左ペインの中カテゴリ内スクロール枠（タグ数が多いカテゴリ用）。ホイールの委譲はWindow_PreviewMouseWheelで
    // 一元的に「手動で」処理する（ネストしたScrollViewer自身のネイティブなホイール処理に頼ると、
    // RebuildSidebar()のたびに作り直される動的な要素では不安定になることが分かったため、
    // GridScroller等の既存スクロール領域と同じ「必ずScrollToVerticalOffsetで自前駆動する」方式に統一する）。
    private readonly List<ScrollViewer> _tagCategoryScrollers = [];

    // 右サイドバーのファイル一覧、タグ表示の折り返しあり/なし。タグ閲覧/タグ動画で共通。
    private bool _tagFileListWrapTags = true;

    // 右サイドバー（抽出/タグ閲覧/タグ動画で共有）の幅。GridSplitterでドラッグ変更でき、永続化する。
    private double _rightSidebarWidth = 300;

    // 左サイドバーの幅。GridSplitterでドラッグ変更でき、永続化する。
    private double _leftSidebarWidth = 300;

    // 移動先フォルダ（複数登録し、ラジオボタンでどこへ移動するか選ぶ。タグ閲覧/タグ動画で別管理）
    private List<string> _tagMoveFolders = [];
    private string? _tagMoveTargetFolder;
    private List<string> _tagVideoMoveFolders = [];
    private string? _tagVideoMoveTargetFolder;

    // 移動・削除で開いていたファイルが無くなった後、次のファイルを自動で開くか（falseなら閉じたままにする）
    private bool _openNextAfterRemove = true;

    // 左ペイン「プリセットで設定」の開閉状態（タグ閲覧/タグ動画共通）
    private bool _tagPresetPaneOpen = true;

    // Archive state
    private string? _archivePath;
    private List<string> _imageNames = [];
    private byte[]?[]? _thumbData;
    private BitmapSource?[]? _thumbnails;
    // サムネイルキャッシュ(_thumbData)自体の画素数。表示サイズ計算用でズームしても変わらない。
    private (int W, int H)[]? _thumbSrcSizes;
    private List<ImageCard> _cards = [];
    // ズーム後にサムネイルを実解像度で作り直すためのデバウンス用
    private DispatcherTimer? _redecodeTimer;
    private CancellationTokenSource? _redecodeCts;

    // Selection
    private int? _selectStart;
    private int? _selectEnd;
    private bool _selectionConfirmed;

    // Display
    private int _thumbSize = Theme.ThumbSizeDefault;
    private string _cardOrient = "portrait";
    private string _folderSort = "name";
    private string _folderSortDir = "asc";

    // Navigation
    private List<string> _folderArchives = [];
    private int _currentArchiveIndex = -1;
    private string? _folderRoot; // ソースフォルダのルート（サブフォルダ再帰の起点）

    // Viewer
    private int _viewerIndex;
    private bool _viewerOpen;

    // Extract
    private List<ExtractEntry> _extractEntries = [];
    private string _extractOutputFolder = "";
    // ファイル検索の結果。今開いているファイルが含まれている間（_extractFileIndex >= 0）は前後移動もこの順で行う
    private List<string> _extractFileList = [];
    private int _extractFileIndex = -1;
    // タグ閲覧の「抽出モードで開く」で開いたファイル。これを開いている間は移動アクションを無効にする
    // （抽出後にタグ閲覧へ戻ってタグを付ける使い方なので、移動で検索結果・タグの紐付けを崩さない）
    private string? _extractFromTagPath;

    // モード切替で閉じたファイルを、そのモードに戻った時に開き直すための記憶（タグ閲覧/タグ動画のみ）
    private string? _tagLastOpenedPath;
    private string? _tagVideoLastOpenedPath;

    // Video
    private string? _videoPath;
    private List<string> _videoFiles = [];
    private int _currentVideoIndex = -1;
    private LibVLC? _libVlc;
    // libVLCの初期化（本体DLLとプラグインの読み込み）だけで1秒前後かかるため、初回再生時ではなく
    // 起動直後から裏で走らせる。生成済みTaskを保持して、再生側はこれをawaitするだけにする。
    private Task<LibVLC>? _libVlcInit;
    private LibVLCSharp.Shared.MediaPlayer? _vlcPlayer;
    private DispatcherTimer? _videoTimer;
    private bool _seekDragging;
    private int _videoVolume = 80;
    private int _volumeBeforeMute = 80;
    private bool _isMuted;
    private string _videoScrollAmount = "30"; // "10","30","60","300","percent"
    private string _videoEndAction = "stop"; // "stop", "loop", "next"
    private bool _videoEndHandled;
    private LibVLCSharp.WPF.VideoView? _videoView; // created/destroyed dynamically
    private bool _videoTheaterMode;

    // Presets
    private Dictionary<string, PresetData> _extractPresets = new();
    private string _extractCurrentPreset = "";
    private List<ActionItem> _extractActions = [];
    private List<string> _extractSourceFolders = [];
    private string _extractTrashFolder = "";

    // Image browse
    private Dictionary<string, PresetData> _imagePresets = new();
    private string _imageCurrentPreset = "";
    private List<ActionItem> _imageActions = [];
    private List<string> _imageSourceFolders = [];
    private string _imageTrashFolder = "";
    private string? _imageFolderPath;
    private List<string> _imagePaths = [];

    // Rating (昇降格)
    private Dictionary<string, RatingPresetData> _ratingPresets = new();
    private string _ratingCurrentPreset = "";
    private RatingPresetData? _currentRatingData;
    private int _ratingJudgmentLevel = 0; // 0-8 for "0→1" through "8→9"

    // Video Rating (動画昇降格)
    private Dictionary<string, RatingPresetData> _videoRatingPresets = new();
    private string _videoRatingCurrentPreset = "";
    private RatingPresetData? _currentVideoRatingData;
    private int _videoRatingJudgmentLevel = 0;

    // Viewer
    private string _imageScaleMode = "Default";
    private string _statusBeforeViewer = "";

    // Undo
    private string? _undoSrc; // 移動先（現在のパス）
    private string? _undoDst; // 移動元（戻す先）
    private string? _undoMode; // 移動時のモード

    // Loading
    private CancellationTokenSource? _loadCts;
    // 直近のアーカイブ読み込み。キャンセル後もTaskが終わるまではアーカイブを開いたままなので、
    // 移動・削除・名前変更の前にこれの完了を待ってファイルのロックが外れたことを保証する。
    private Task? _archiveLoadTask;
    private CancellationTokenSource? _archiveLoadCts;
    private bool _loadingConfig;

    [DllImport("shell32.dll")]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);


    public MainWindow()
    {
        InitializeComponent();
    }

    // ======== INITIALIZATION ========

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try { SetCurrentProcessExplicitAppUserModelID("ArchiveViewer.V02"); } catch { }

        _config = ConfigService.Load();
        _loadingConfig = true;
        LoadConfigToState();
        _loadingConfig = false;
        TagDatabaseService.SetMode(_tagDbMode == "production" ? TagDbMode.Production : TagDbMode.Demo);
        UpdateTagDbModeButton();
        ApplyTagFileListWrapSetting();
        LeftSidebarCol.Width = new GridLength(_leftSidebarWidth);
        SwitchMode(_config.State.LastMode);
        UpdateSortButtons();
        UpdateOrientButtons();
        UpdateVideoEndActionButtons();
        UpdateVideoScrollButtons();
        InitTouchMode();
        if (_config.State.TouchMode) SetTouchMode(true);

        // 初回再生の待ち時間をなくすため、libVLCの初期化を起動直後から裏で走らせておく
        _ = EnsureLibVlcAsync();
    }

    private void LoadConfigToState()
    {
        _extractPresets = _config.ExtractPresets;
        _extractCurrentPreset = _config.State.ExtractCurrentPreset;
        _extractOutputFolder = _config.State.ExtractOutputFolder;
        TxtExtractSearchText.Text = _config.State.ExtractSearchText ?? "";
        _folderSort = _config.State.FolderSort;
        _folderSortDir = string.IsNullOrEmpty(_config.State.FolderSortDir) ? "asc" : _config.State.FolderSortDir;
        _cardOrient = _config.State.CardOrient;
        _videoVolume = _config.State.VideoVolume;
        _videoEndAction = _config.State.VideoEndAction;
        _thumbSize = _config.State.ThumbSize > 0 ? _config.State.ThumbSize : Theme.ThumbSizeDefault;
        _videoScrollAmount = !string.IsNullOrEmpty(_config.State.VideoScrollAmount) ? _config.State.VideoScrollAmount : "30";
        _imageScaleMode = !string.IsNullOrEmpty(_config.State.ImageScaleMode) ? _config.State.ImageScaleMode : "Default";
        _tagDbMode = string.IsNullOrEmpty(_config.State.TagDbMode) ? "demo" : _config.State.TagDbMode;
        _tagSourceFolders = _config.State.TagSourceFolders ?? [];
        _tagDisabledFolders = _config.State.TagDisabledFolders ?? [];
        _tagPickerDialogWidth = _config.State.TagPickerDialogWidth > 0 ? _config.State.TagPickerDialogWidth : 1240;
        _tagPickerDialogHeight = _config.State.TagPickerDialogHeight > 0 ? _config.State.TagPickerDialogHeight : 720;

        _tagSearchTagIds = _config.State.TagSearchTagIds ?? [];
        RbTagSearchAnd.IsChecked = _config.State.TagSearchMatchAll;
        RbTagSearchOr.IsChecked = !_config.State.TagSearchMatchAll;
        TxtTagSearchText.Text = _config.State.TagSearchText ?? "";
        ChkSearchNoTags.IsChecked = _config.State.TagSearchNoTags;
        ChkSearchHasTags.IsChecked = _config.State.TagSearchHasTags;
        ChkSearchNoTitle.IsChecked = _config.State.TagSearchNoTitle;
        ChkSearchHasTitle.IsChecked = _config.State.TagSearchHasTitle;

        _tagVideoSourceFolders = _config.State.TagVideoSourceFolders ?? [];
        _tagVideoDisabledFolders = _config.State.TagVideoDisabledFolders ?? [];
        _tagVideoSearchTagIds = _config.State.TagVideoSearchTagIds ?? [];
        RbTagVideoSearchAnd.IsChecked = _config.State.TagVideoSearchMatchAll;
        RbTagVideoSearchOr.IsChecked = !_config.State.TagVideoSearchMatchAll;
        TxtTagVideoSearchText.Text = _config.State.TagVideoSearchText ?? "";
        ChkSearchVideoNoTags.IsChecked = _config.State.TagVideoSearchNoTags;
        ChkSearchVideoHasTags.IsChecked = _config.State.TagVideoSearchHasTags;
        ChkSearchVideoNoTitle.IsChecked = _config.State.TagVideoSearchNoTitle;
        ChkSearchVideoHasTitle.IsChecked = _config.State.TagVideoSearchHasTitle;

        _tagChecklistSort = _config.State.TagChecklistSort switch
        {
            "default" or "usage" or "name" => _config.State.TagChecklistSort,
            _ => _config.State.TagChecklistSortByUsage ? "usage" : "default"
        };
        _tagFileListWrapTags = _config.State.TagFileListWrapTags;
        _rightSidebarWidth = _config.State.RightSidebarWidth > 0 ? _config.State.RightSidebarWidth : 300;
        _leftSidebarWidth = _config.State.LeftSidebarWidth > 0 ? _config.State.LeftSidebarWidth : 300;

        _tagMoveFolders = _config.State.TagMoveFolders ?? [];
        _tagMoveTargetFolder = _config.State.TagMoveTargetFolder;
        _tagVideoMoveFolders = _config.State.TagVideoMoveFolders ?? [];
        _tagVideoMoveTargetFolder = _config.State.TagVideoMoveTargetFolder;
        _openNextAfterRemove = _config.State.OpenNextAfterRemove;
        _tagPresetPaneOpen = _config.State.TagPresetPaneOpen;
        _touchScale = _config.State.TouchScale;
        _touchNextOnRight = _config.State.TouchNextOnRight;

        LoadPreset(_extractCurrentPreset, _extractPresets, ref _extractActions, ref _extractSourceFolders, ref _extractTrashFolder);
        _imagePresets = _config.ImagePresets;
        _imageCurrentPreset = _config.State.ImageCurrentPreset;
        LoadPreset(_imageCurrentPreset, _imagePresets, ref _imageActions, ref _imageSourceFolders, ref _imageTrashFolder);
        _ratingPresets = _config.RatingPresets;
        _ratingCurrentPreset = _config.State.RatingCurrentPreset;
        _ratingJudgmentLevel = _config.State.RatingJudgmentLevel;
        LoadRatingPreset();
        _videoRatingPresets = _config.VideoRatingPresets;
        _videoRatingCurrentPreset = _config.State.VideoRatingCurrentPreset;
        _videoRatingJudgmentLevel = _config.State.VideoRatingJudgmentLevel;
        LoadVideoRatingPreset();
    }

    private void LoadPreset(string name, Dictionary<string, PresetData> presets,
        ref List<ActionItem> actions, ref List<string> folders, ref string trash,
        bool isVideo = false)
    {
        if (presets.TryGetValue(name, out var preset))
        {
            actions = preset.Actions.Select(a => a.Clone()).ToList();
            // Video presets store folders in VideoFolders, others in SourceFolders
            var src = isVideo ? preset.VideoFolders : preset.SourceFolders;
            // Fallback: if the expected list is empty, try the other
            if (src.Count == 0)
                src = isVideo ? preset.SourceFolders : preset.VideoFolders;
            folders = new List<string>(src);
            trash = preset.TrashFolder;
        }
        else
        {
            actions = ConfigService.GetDefaultActions();
            folders = [];
            trash = "";
        }
    }

    /// <summary>
    /// 状態をconfigオブジェクトに反映（メモリのみ、ファイルには書かない）
    /// </summary>
    private void SyncStateToConfig()
    {
        _config.State.ExtractCurrentPreset = _extractCurrentPreset;
        _config.State.ExtractOutputFolder = _extractOutputFolder;
        _config.State.ExtractSearchText = TxtExtractSearchText.Text;
        _config.State.FolderSort = _folderSort;
        _config.State.FolderSortDir = _folderSortDir;
        _config.State.CardOrient = _cardOrient;
        _config.State.VideoVolume = _videoVolume;
        _config.State.VideoEndAction = _videoEndAction;
        _config.State.ThumbSize = _thumbSize;
        _config.State.VideoScrollAmount = _videoScrollAmount;
        _config.State.ImageScaleMode = _imageScaleMode;
        _config.State.LastMode = _mode;
        _config.State.ExtractPresetOrder = [.. _extractPresets.Keys];
        _config.State.ImageCurrentPreset = _imageCurrentPreset;
        _config.State.ImagePresetOrder = [.. _imagePresets.Keys];
        _config.State.RatingCurrentPreset = _ratingCurrentPreset;
        _config.State.RatingPresetOrder = [.. _ratingPresets.Keys];
        _config.State.RatingJudgmentLevel = _ratingJudgmentLevel;
        _config.State.VideoRatingCurrentPreset = _videoRatingCurrentPreset;
        _config.State.VideoRatingPresetOrder = [.. _videoRatingPresets.Keys];
        _config.State.VideoRatingJudgmentLevel = _videoRatingJudgmentLevel;
        _config.State.Theme = Theme.CurrentThemeName;
        _config.State.TagDbMode = _tagDbMode;
        _config.State.TagSourceFolders = _tagSourceFolders;
        _config.State.TagDisabledFolders = _tagDisabledFolders;
        _config.State.TagPickerDialogWidth = _tagPickerDialogWidth;
        _config.State.TagPickerDialogHeight = _tagPickerDialogHeight;
        _config.State.TagSearchTagIds = _tagSearchTagIds;
        _config.State.TagSearchMatchAll = RbTagSearchAnd.IsChecked == true;
        _config.State.TagSearchText = TxtTagSearchText.Text;
        _config.State.TagSearchNoTags = ChkSearchNoTags.IsChecked == true;
        _config.State.TagSearchHasTags = ChkSearchHasTags.IsChecked == true;
        _config.State.TagSearchNoTitle = ChkSearchNoTitle.IsChecked == true;
        _config.State.TagSearchHasTitle = ChkSearchHasTitle.IsChecked == true;

        _config.State.TagVideoSourceFolders = _tagVideoSourceFolders;
        _config.State.TagVideoDisabledFolders = _tagVideoDisabledFolders;
        _config.State.TagVideoSearchTagIds = _tagVideoSearchTagIds;
        _config.State.TagVideoSearchMatchAll = RbTagVideoSearchAnd.IsChecked == true;
        _config.State.TagVideoSearchText = TxtTagVideoSearchText.Text;
        _config.State.TagVideoSearchNoTags = ChkSearchVideoNoTags.IsChecked == true;
        _config.State.TagVideoSearchHasTags = ChkSearchVideoHasTags.IsChecked == true;
        _config.State.TagVideoSearchNoTitle = ChkSearchVideoNoTitle.IsChecked == true;
        _config.State.TagVideoSearchHasTitle = ChkSearchVideoHasTitle.IsChecked == true;
        _config.State.TagChecklistSort = _tagChecklistSort;
        _config.State.TagChecklistSortByUsage = _tagChecklistSort == "usage";
        _config.State.TagFileListWrapTags = _tagFileListWrapTags;
        _config.State.RightSidebarWidth = _rightSidebarWidth;
        _config.State.LeftSidebarWidth = _leftSidebarWidth;

        _config.State.TagMoveFolders = _tagMoveFolders;
        _config.State.TagMoveTargetFolder = _tagMoveTargetFolder;
        _config.State.TagVideoMoveFolders = _tagVideoMoveFolders;
        _config.State.TagVideoMoveTargetFolder = _tagVideoMoveTargetFolder;
        _config.State.OpenNextAfterRemove = _openNextAfterRemove;
        _config.State.TagPresetPaneOpen = _tagPresetPaneOpen;
        _config.State.TouchMode = _touchMode;
        _config.State.TouchScale = _touchScale;
        _config.State.TouchNextOnRight = _touchNextOnRight;
    }

    /// <summary>
    /// 状態のみファイルに保存（プリセット順序・選択・UI設定）
    /// </summary>
    private void SaveStateOnly()
    {
        SyncStateToConfig();
        ConfigService.SaveState(_config);
    }

    /// <summary>
    /// プリセットデータをファイルに保存（「保存」ボタン押下時のみ）
    /// </summary>
    private void SavePresets()
    {
        // 現在のプリセットデータをconfigに反映（既存のCategoryを保持、存在するプリセットのみ）
        if (!string.IsNullOrEmpty(_extractCurrentPreset) && _extractPresets.ContainsKey(_extractCurrentPreset))
        {
            var existing = _extractPresets[_extractCurrentPreset];
            _extractPresets[_extractCurrentPreset] = new PresetData
            {
                Actions = _extractActions.Select(a => a.Clone()).ToList(),
                SourceFolders = new List<string>(_extractSourceFolders),
                TrashFolder = _extractTrashFolder,
                Category = existing.Category
            };
        }
        _config.ExtractPresets = _extractPresets;

        if (!string.IsNullOrEmpty(_imageCurrentPreset) && _imagePresets.ContainsKey(_imageCurrentPreset))
        {
            var existing = _imagePresets[_imageCurrentPreset];
            _imagePresets[_imageCurrentPreset] = new PresetData
            {
                Actions = _imageActions.Select(a => a.Clone()).ToList(),
                SourceFolders = new List<string>(_imageSourceFolders),
                TrashFolder = _imageTrashFolder,
                Category = existing.Category
            };
        }
        _config.ImagePresets = _imagePresets;

        // Rating presets are saved directly (no editing fields to sync)
        _config.RatingPresets = _ratingPresets;
        _config.VideoRatingPresets = _videoRatingPresets;

        SyncStateToConfig();
        ConfigService.SavePresets(_config);
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // モードとソート順を保持
        SaveStateOnly();
        StopVideo();
        _loadCts?.Cancel();
    }

    // ======== MODE SWITCHING ========

    private void ClearStatusBar()
    {
        SetStatus("");
        TxtFileSize.Text = "";
        TxtFileDates.Text = "";
        TxtFileCounter.Text = "";
        TxtCurrentFile.Text = "";
        TxtFilePosition.Text = "";
        TxtPrevFile.Text = "";
        TxtNextFile.Text = "";
    }

    private void SwitchMode(string mode)
    {
        // 抽出リストは開いていたアーカイブの範囲指定なので、モード切替で閉じるときに持ち越さない
        if (_extractEntries.Count > 0)
        {
            int pending = _extractEntries.Count(entry => !entry.Extracted);
            if (pending > 0 && new Dialogs.ConfirmDialog(
                    $"抽出リストに未抽出の項目が{pending}件あります。\nモードを切り替えると抽出リストはクリアされます。続けますか？")
                { Owner = this }.ShowDialog() != true)
            {
                UpdateModeButtons(); // クリックでトグルが切り替わった分を今のモードに戻す
                return;
            }
            _extractEntries.Clear();
            RebuildExtractList();
        }

        // タグ閲覧/タグ動画で開いていたファイルは、戻ってきた時に開き直す
        if (_mode == "tag") _tagLastOpenedPath = _archivePath;
        else if (_mode == "tagvideo") _tagVideoLastOpenedPath = _videoPath;
        _extractFromTagPath = null;

        ClearStatusBar();
        LoadCancelledPanel.Visibility = Visibility.Collapsed;
        _mode = mode;
        UpdateModeButtons();

        // Show/hide extract UI
        bool isExtract = mode == "extract";
        bool isTag = mode == "tag";
        bool isTagVideo = mode == "tagvideo";
        BtnExtractRange.Visibility = isExtract ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSelection.Visibility = isExtract ? Visibility.Visible : Visibility.Collapsed;
        bool showRightSidebar = isExtract || isTag || isTagVideo;
        RightSidebarCol.Width = showRightSidebar ? new GridLength(_rightSidebarWidth) : new GridLength(0);
        RightSidebarSplitterCol.Width = showRightSidebar ? new GridLength(6) : new GridLength(0);
        RightSidebar.Visibility = showRightSidebar ? Visibility.Visible : Visibility.Collapsed;
        ExtractRightSidebarContent.Visibility = isExtract ? Visibility.Visible : Visibility.Collapsed;
        TagRightSidebarContent.Visibility = isTag ? Visibility.Visible : Visibility.Collapsed;
        TagVideoRightSidebarContent.Visibility = isTagVideo ? Visibility.Visible : Visibility.Collapsed;

        // Show/hide video — モード切替時に動画を閉じる
        bool isVideo = mode == "video" || mode == "tagvideo";
        if (!isVideo && _videoPath != null)
        {
            StopVideo();
            _videoPath = null;
            VideoOverlay.Visibility = Visibility.Collapsed;
        }
        else
        {
            VideoOverlay.Visibility = isVideo && _videoPath != null ? Visibility.Visible : Visibility.Collapsed;
        }

        // モード切替時にコンテンツを閉じる
        bool isImage = mode == "image";
        if (_viewerOpen) CloseViewer();
        if (_archivePath != null)
        {
            _archivePath = null;
            _imageNames.Clear();
            _thumbData = null;
            _thumbnails = null;
            _thumbSrcSizes = null;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            _selectStart = null;
            _selectEnd = null;
            _folderArchives.Clear();
            _currentArchiveIndex = -1;
            _extractFileIndex = -1;
        }
        if (_imageFolderPath != null)
        {
            _imageFolderPath = null;
            _imagePaths.Clear();
            _imageNames.Clear();
            _thumbData = null;
            _thumbnails = null;
            _thumbSrcSizes = null;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            _selectStart = null;
            _selectEnd = null;
        }

        // Show grid for browse/extract/image
        GridScroller.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;

        EmptyMessage.Visibility = isVideo && _videoPath != null ? Visibility.Collapsed : Visibility.Visible;
        if (EmptyMessage.Visibility == Visibility.Visible)
        {
            var tb = EmptyMessage.Children.OfType<TextBlock>().LastOrDefault();
            if (tb != null) tb.Text = isTagVideo ? "有効なソースフォルダからランダム選択、またはファイル一覧から選んでください"
                : isVideo ? "動画ファイルを「開く」で選択"
                : isImage ? "画像フォルダを「開く」で選択またはドロップ"
                : "アーカイブをドロップまたは「開く」で選択";
        }

        // 上で書き換えた右サイドバー等の構成を、タッチモード中はタッチ用の構成へ戻す
        if (_touchMode) ApplyTouchLayout();

        RebuildSidebar();

        if (isTag && _tagLastOpenedPath != null)
        {
            var path = _tagLastOpenedPath;
            _tagLastOpenedPath = null;
            if (File.Exists(path))
            {
                _tagFileIndex = _tagFileList.IndexOf(path);
                _folderRoot = null;
                LoadArchive(path);
            }
        }
        else if (isTagVideo && _tagVideoLastOpenedPath != null)
        {
            var path = _tagVideoLastOpenedPath;
            _tagVideoLastOpenedPath = null;
            if (File.Exists(path))
            {
                _tagVideoFileIndex = _tagVideoFileList.IndexOf(path);
                PlayVideo(path, trackSiblings: false);
            }
        }
    }

    private void UpdateModeButtons()
    {
        BtnBrowse.IsChecked = _mode == "browse";
        BtnExtract.IsChecked = _mode == "extract";
        BtnVideo.IsChecked = _mode == "video";
        BtnImage.IsChecked = _mode == "image";
        BtnRating.IsChecked = _mode == "rating";
        BtnTag.IsChecked = _mode == "tag";
        BtnTagVideo.IsChecked = _mode == "tagvideo";
        UpdateTouchModeButtons();
    }

    private void RightSidebarSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _rightSidebarWidth = RightSidebarCol.ActualWidth;
        SaveStateOnly();
    }

    private void LeftSidebarSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _leftSidebarWidth = LeftSidebarCol.ActualWidth;
        SaveStateOnly();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e) => SwitchMode("browse");
    private void BtnExtract_Click(object sender, RoutedEventArgs e) => SwitchMode("extract");
    private void BtnVideo_Click(object sender, RoutedEventArgs e) => SwitchMode("video");
    private void BtnImage_Click(object sender, RoutedEventArgs e) => SwitchMode("image");
    private void BtnRating_Click(object sender, RoutedEventArgs e) => SwitchMode("rating");
    private void BtnTag_Click(object sender, RoutedEventArgs e) => SwitchMode("tag");
    private void BtnTagVideo_Click(object sender, RoutedEventArgs e) => SwitchMode("tagvideo");

    // ======== SIDEBAR ========

    private void RebuildSidebar()
    {
        var scrollPos = SidebarScroller.VerticalOffset;

        LeftSidebar.Children.Clear();
        BuildPinnedTagHeader();

        if (_touchMode)
        {
            // タッチモードの左パネルはタグ付け専用（フォルダ管理・移動先・テーマ等はPCモードで設定する）
            BuildTouchSidebar();
            Dispatcher.InvokeAsync(() => SidebarScroller.ScrollToVerticalOffset(scrollPos),
                System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        switch (_mode)
        {
            case "browse":
                BuildBrowseSidebar();
                break;
            case "extract":
                BuildExtractSidebar();
                break;
            case "video":
                BuildVideoSidebar();
                break;
            case "image":
                BuildImageSidebar();
                break;
            case "rating":
                BuildRatingSidebar();
                break;
            case "tag":
                BuildTagSidebar();
                break;
            case "tagvideo":
                BuildTagVideoSidebar();
                break;
        }

        // Thumbnail size selector (image-related modes only)
        if (_mode != "video" && _mode != "tagvideo")
        {
            AddSidebarSeparator();
            BuildThumbSizeSelector();
        }

        // Theme selector (common to all modes)
        AddSidebarSeparator();
        BuildThemeSelector();

        // Restore scroll position after layout completes
        Dispatcher.InvokeAsync(() => SidebarScroller.ScrollToVerticalOffset(scrollPos),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void BtnTagDbMode_Click(object sender, RoutedEventArgs e)
    {
        var switchingToProduction = TagDatabaseService.CurrentMode == TagDbMode.Demo;
        if (switchingToProduction)
        {
            if (MessageBox.Show("本番タグDBに切り替えます。実データを扱いますがよろしいですか？", "タグDB切り替え",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        var newMode = switchingToProduction ? TagDbMode.Production : TagDbMode.Demo;
        TagDatabaseService.SetMode(newMode);
        _tagDbMode = newMode == TagDbMode.Production ? "production" : "demo";
        SaveStateOnly();
        UpdateTagDbModeButton();
    }

    private void UpdateTagDbModeButton()
    {
        if (TagDatabaseService.CurrentMode == TagDbMode.Production)
        {
            BtnTagDbMode.Content = "⚠ タグDB: 本番";
            BtnTagDbMode.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#ef4444")!);
        }
        else
        {
            BtnTagDbMode.Content = "🧪 タグDB: デモ";
            BtnTagDbMode.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22c55e")!);
        }
        BtnTagDbMode.Foreground = ContrastForeground(BtnTagDbMode.Background);
    }

    private void BuildThumbSizeSelector()
    {
        AddSidebarLabel("サムネサイズ");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var sizes = new (string Label, int Size)[] { ("小", 240), ("中", 480), ("大", 720), ("特大", 960) };
        foreach (var (label, size) in sizes)
        {
            var rb = new System.Windows.Controls.RadioButton
            {
                Content = label,
                IsChecked = _thumbSize == size,
                GroupName = "ThumbSize",
                Foreground = Theme.TextBrush,
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var s = size;
            rb.Click += (_, _) =>
            {
                if (_thumbSize == s) return;
                _thumbSize = s;
                ResizeThumbnails();
            };
            panel.Children.Add(rb);
        }
        LeftSidebar.Children.Add(panel);
    }

    private void BuildThemeSelector()
    {
        AddSidebarLabel("テーマ");
        var combo = new System.Windows.Controls.ComboBox
        {
            Width = 200,
            Margin = new Thickness(0, 0, 0, 4),
            FontFamily = new System.Windows.Media.FontFamily("Yu Gothic UI"),
            FontSize = 13,
            Cursor = Cursors.Hand
        };
        foreach (var preset in Theme.Presets)
        {
            var name = preset.Name;
            var accentBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(preset.Accent)!);
            var bgBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(preset.Bg)!);

            var swatch = new System.Windows.Shapes.Rectangle
            {
                Width = 16, Height = 16,
                Fill = accentBrush,
                RadiusX = 2, RadiusY = 2,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var bgSwatch = new System.Windows.Shapes.Rectangle
            {
                Width = 16, Height = 16,
                Fill = bgBrush,
                RadiusX = 2, RadiusY = 2,
                Stroke = Theme.BorderBrush,
                StrokeThickness = 1,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var label = new TextBlock
            {
                Text = name,
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new System.Windows.Media.FontFamily("Yu Gothic UI"),
                FontSize = 13
            };
            var itemPanel = new StackPanel { Orientation = Orientation.Horizontal };
            itemPanel.Children.Add(swatch);
            itemPanel.Children.Add(bgSwatch);
            itemPanel.Children.Add(label);

            var item = new ComboBoxItem { Content = itemPanel, Tag = name };
            combo.Items.Add(item);

            if (name == Theme.CurrentThemeName)
                combo.SelectedItem = item;
        }
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem item && item.Tag is string name)
            {
                Theme.ApplyTheme(name);
                SaveStateOnly();
                RebuildSidebar();
            }
        };
        LeftSidebar.Children.Add(combo);
    }

    private void BuildBrowseSidebar()
    {
        // 旧閲覧モード — 現在は無効化 (Collapsed)
        // 昇降格モード(rating)のサイドバーにリダイレクト
        BuildRatingSidebar();
    }

    private void BuildExtractSidebar()
    {
        // Extract output folder
        AddSidebarLabel("抽出先フォルダ");
        var folderPanel = new StackPanel { Orientation = Orientation.Horizontal };
        var folderText = new TextBlock
        {
            Text = string.IsNullOrEmpty(_extractOutputFolder) ? "(未設定)" : _extractOutputFolder,
            Foreground = Theme.SubtextBrush,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 200
        };
        folderPanel.Children.Add(folderText);
        var folderBtn = CreateSidebarButton("📁", () =>
        {
            var dlg = new System.Windows.Forms.FolderBrowserDialog();
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                _extractOutputFolder = dlg.SelectedPath;
                RebuildSidebar();
            }
        });
        folderPanel.Children.Add(folderBtn);
        LeftSidebar.Children.Add(folderPanel);

        AddSidebarSeparator();

        // Preset
        BuildPresetSection(_extractCurrentPreset, _extractPresets,
            (name) => { _extractCurrentPreset = name; LoadPreset(name, _extractPresets, ref _extractActions, ref _extractSourceFolders, ref _extractTrashFolder); ClearStatusBar(); SaveStateOnly(); RebuildSidebar(); },
            () => ManagePresets(ref _extractCurrentPreset, ref _extractPresets, ref _extractActions, ref _extractSourceFolders, ref _extractTrashFolder));

        // Settings button
        var settingsBtn = CreateSidebarButton("⚙ プリセット設定", () => OpenSettings(
            _extractActions, _extractSourceFolders, _extractTrashFolder, "ソースフォルダ", false,
            (r) => { _extractActions = r.Actions; _extractSourceFolders = r.Folders; _extractTrashFolder = r.TrashFolder; }));
        settingsBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(settingsBtn);

        AddSidebarSeparator();

        // Actions (execute only)
        bool fromTag = _extractFromTagPath != null && _archivePath == _extractFromTagPath;
        if (fromTag)
        {
            var backBtn = CreateSidebarButton("🏷 タグ閲覧に戻る", () => SwitchMode("tag"));
            backBtn.Margin = new Thickness(0, 0, 0, 4);
            LeftSidebar.Children.Add(backBtn);
            AddSidebarText("タグ閲覧から開いたファイルのため移動はできません");
        }
        BuildActionButtons(_extractActions, (a) => ExecuteAction(a), disableMoves: fromTag);
        AddOpenNextAfterRemoveCheckBox(LeftSidebar, fontSize: 13);

        AddSidebarSeparator();

        BuildUndoButton();

        // Source folders (open only)
        BuildFolderButtons("ソースフォルダ", _extractSourceFolders,
            (f) => OpenFromFolder(f),
            (f) => OpenRandomFromFolder(f));

        AddSidebarSeparator();
        BuildTrashDisplay(_extractTrashFolder);

        RebuildExtractFileListPanel();
    }

    private void BuildVideoSidebar()
    {
        // Video file
        if (_videoPath != null)
        {
            AddSidebarLabel("動画ファイル");
            AddSidebarText(Path.GetFileName(_videoPath));
            AddSidebarSeparator();
        }

        // Preset selection (video-specific)
        BuildVideoRatingPresetSection();

        // Settings button
        var settingsBtn = CreateSidebarButton("⚙ 昇降格設定", () => OpenVideoRatingSettings());
        settingsBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(settingsBtn);

        AddSidebarSeparator();

        // Judgment level selector
        BuildVideoJudgmentLevelSelector();

        AddSidebarSeparator();

        // Action buttons (video)
        BuildVideoRatingActionButtons();

        AddSidebarSeparator();

        BuildUndoButton();

        // Source folders for current judgment level (video)
        BuildVideoRatingSourceFolderButtons();

        AddSidebarSeparator();

        // Delete folder display
        if (_currentVideoRatingData != null)
            BuildTrashDisplay(_currentVideoRatingData.DeleteFolders[_videoRatingJudgmentLevel]);
    }

    private void BuildImageSidebar()
    {
        // Working folder
        if (_imageFolderPath != null)
        {
            AddSidebarLabel("画像フォルダ");
            AddSidebarText(_imageFolderPath);
            AddSidebarSeparator();
        }

        // Preset
        BuildPresetSection(_imageCurrentPreset, _imagePresets,
            (name) => { _imageCurrentPreset = name; LoadPreset(name, _imagePresets, ref _imageActions, ref _imageSourceFolders, ref _imageTrashFolder); ClearStatusBar(); SaveStateOnly(); RebuildSidebar(); },
            () => ManagePresets(ref _imageCurrentPreset, ref _imagePresets, ref _imageActions, ref _imageSourceFolders, ref _imageTrashFolder));

        // Settings button
        var settingsBtn = CreateSidebarButton("⚙ プリセット設定", () => OpenSettings(
            _imageActions, _imageSourceFolders, _imageTrashFolder, "画像フォルダ", false,
            (r) => { _imageActions = r.Actions; _imageSourceFolders = r.Folders; _imageTrashFolder = r.TrashFolder; }));
        settingsBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(settingsBtn);

        AddSidebarSeparator();

        // Actions
        BuildActionButtons(_imageActions, (a) => ExecuteImageAction(a));

        AddSidebarSeparator();

        BuildUndoButton();

        // Source folders
        BuildFolderButtons("画像フォルダ", _imageSourceFolders,
            (f) => LoadImageFolder(f),
            (f) => LoadImageFolder(f));

        AddSidebarSeparator();
        BuildTrashDisplay(_imageTrashFolder);
    }

    // ======== TAG SIDEBAR ========

    /// <summary>「🗑 タグを外す」モードに入ったときのファイル。表示中ファイルと違えば（別ファイルに移ったら）解除扱い。</summary>
    private string? _tagRemoveModePath;

    /// <summary>
    /// タグ閲覧/タグ動画共通。「作業フォルダ」「作品名」をスクロールに追従しない左ペイン上部の固定領域に表示する。
    /// CurrentTagFilePath/CurrentTagDomain経由でモードに応じた対象（_archivePath/_videoPath）を自動的に見る。
    /// </summary>
    private void BuildPinnedTagHeader()
    {
        LeftSidebarPinned.Children.Clear();

        if (_mode != "tag" && _mode != "tagvideo")
        {
            LeftSidebarPinned.Visibility = Visibility.Collapsed;
            return;
        }

        var path = CurrentTagFilePath;
        if (path == null)
        {
            LeftSidebarPinned.Visibility = Visibility.Collapsed;
            return;
        }
        LeftSidebarPinned.Visibility = Visibility.Visible;

        if (_touchMode)
        {
            // タッチモードは設定済みタグだけを出す（ファイル操作・作品名入力・Web検索はPCモードで行う）
            AddCurrentTagChipsSection(path);
            AddSidebarSeparator(LeftSidebarPinned, margin: 5);
            return;
        }

        AddSidebarLabel("作業フォルダ", LeftSidebarPinned, fontSize: 12, marginTop: 0, marginBottom: 2);
        AddSidebarText(Path.GetDirectoryName(path) ?? "", LeftSidebarPinned, fontSize: 12);

        var fileButtonRow = new UniformGrid { Columns = 3 };
        var openFileLocationBtn = CreateSidebarButton("📂 開く", () => OpenCurrentFileLocationInExplorer());
        openFileLocationBtn.Padding = new Thickness(2, 1, 2, 1);
        openFileLocationBtn.Margin = new Thickness(0, 0, 2, 0);
        openFileLocationBtn.FontSize = 11;
        fileButtonRow.Children.Add(openFileLocationBtn);
        var renameFileBtn = CreateSidebarButton("✏ 名前変更", () => RenameCurrentTagFile());
        renameFileBtn.Padding = new Thickness(2, 1, 2, 1);
        renameFileBtn.Margin = new Thickness(2, 0, 2, 0);
        renameFileBtn.FontSize = 11;
        fileButtonRow.Children.Add(renameFileBtn);
        var deleteBtn = CreateSidebarButton("🗑 削除", () => DeleteCurrentTagFile(), "#7f1d1d");
        deleteBtn.Padding = new Thickness(2, 1, 2, 1);
        deleteBtn.Margin = new Thickness(2, 0, 0, 0);
        deleteBtn.FontSize = 11;
        fileButtonRow.Children.Add(deleteBtn);
        LeftSidebarPinned.Children.Add(fileButtonRow);
        AddOpenNextAfterRemoveCheckBox(LeftSidebarPinned, fontSize: 12);

        AddSidebarSeparator(LeftSidebarPinned, margin: 5);

        AddSidebarLabel("作品名", LeftSidebarPinned, fontSize: 12, marginTop: 0, marginBottom: 2);
        var titleBox = new System.Windows.Controls.TextBox
        {
            Text = GetCurrentWorkTitle() ?? "",
            Background = Theme.PanelBrush,
            Foreground = Theme.TextBrush,
            CaretBrush = Theme.TextBrush,
            BorderBrush = Theme.BorderBrush,
            FontFamily = new FontFamily(Theme.FontFamily),
            FontSize = 12,
            Padding = new Thickness(3)
        };
        titleBox.LostFocus += (_, _) => SaveWorkTitleFromText(titleBox.Text);
        titleBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            SaveWorkTitleFromText(titleBox.Text);
            System.Windows.Input.Keyboard.ClearFocus();
        };
        LeftSidebarPinned.Children.Add(titleBox);

        var searchWebRow = new UniformGrid { Columns = 2, Margin = new Thickness(0, 3, 0, 0) };
        var searchByFileNameBtn = CreateSidebarButton("🔍 ファイル名", () => SearchWebByFileName());
        searchByFileNameBtn.Padding = new Thickness(2, 1, 2, 1);
        searchByFileNameBtn.Margin = new Thickness(0, 0, 2, 0);
        searchByFileNameBtn.FontSize = 11;
        searchByFileNameBtn.ToolTip = "Web検索（ファイル名）";
        searchWebRow.Children.Add(searchByFileNameBtn);
        var searchByWorkTitleBtn = CreateSidebarButton("🔍 作品名", () => SearchWebByWorkTitle());
        searchByWorkTitleBtn.Padding = new Thickness(2, 1, 2, 1);
        searchByWorkTitleBtn.Margin = new Thickness(2, 0, 0, 0);
        searchByWorkTitleBtn.FontSize = 11;
        searchByWorkTitleBtn.ToolTip = "Web検索（作品名）";
        searchWebRow.Children.Add(searchByWorkTitleBtn);
        LeftSidebarPinned.Children.Add(searchWebRow);

        AddSidebarSeparator(LeftSidebarPinned, margin: 5);

        var currentTags = AddCurrentTagChipsSection(path);

        var savePresetBtn = CreateSidebarButton("💾 タグをプリセット登録", () => SaveCurrentTagsAsPreset());
        savePresetBtn.Padding = new Thickness(2, 1, 2, 1);
        savePresetBtn.Margin = new Thickness(0, 3, 0, 0);
        savePresetBtn.FontSize = 11;
        savePresetBtn.ToolTip = "今付いているタグの組み合わせに名前を付けて登録（ファイル一覧の右クリックから貼り付け可）";
        if (currentTags.Count == 0) DisableSidebarButton(savePresetBtn);
        LeftSidebarPinned.Children.Add(savePresetBtn);

        AddSidebarSeparator(LeftSidebarPinned, margin: 5);
    }

    /// <summary>
    /// 固定ヘッダーの「設定済みタグ」（見出し＋タグを外すモードの切替＋タグのチップ）を追加し、表示したタグを返す。
    /// PCモードとタッチモードで共通。
    /// </summary>
    private List<Tag> AddCurrentTagChipsSection(string path)
    {
        var currentTags = GetCurrentFileTags();

        // 削除モードは入ったときのファイルでだけ有効。別のファイルに移ったら自動で解除する
        if (_tagRemoveModePath != path) _tagRemoveModePath = null;
        var removeMode = _tagRemoveModePath != null;

        var tagHeaderRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        var removeModeBtn = CreateSidebarButton(removeMode ? "✓ 終了" : "🗑 タグを外す", () =>
        {
            _tagRemoveModePath = removeMode ? null : path;
            BuildPinnedTagHeader();
        });
        removeModeBtn.Padding = new Thickness(6, 0, 6, 0);
        removeModeBtn.Margin = new Thickness(4, 0, 0, 0);
        removeModeBtn.FontSize = 11;
        removeModeBtn.ToolTip = removeMode
            ? "タグを外すモードを終了（クリックで検索に戻る）"
            : "タグを外すモードに入る（タグをクリックするとこのファイルから外す。別のファイルに移ると自動で解除）";
        if (_touchMode) removeModeBtn.Padding = new Thickness(8, 4, 8, 4); // 指で押せる高さにする
        if (!removeMode && currentTags.Count == 0) DisableSidebarButton(removeModeBtn);
        if (removeMode) removeModeBtn.Background = new SolidColorBrush(Color.FromRgb(0x7f, 0x1d, 0x1d));
        DockPanel.SetDock(removeModeBtn, Dock.Right);
        tagHeaderRow.Children.Add(removeModeBtn);
        AddSidebarLabel("設定済みタグ", tagHeaderRow, fontSize: 12, marginTop: 0, marginBottom: 0);
        LeftSidebarPinned.Children.Add(tagHeaderRow);

        var tagWrapPanel = new WrapPanel();
        foreach (var tag in currentTags)
            tagWrapPanel.Children.Add(BuildTagChipRow(tag, removeMode));
        LeftSidebarPinned.Children.Add(tagWrapPanel);

        return currentTags;
    }

    private void BuildTagSidebar()
    {
        if (_archivePath != null)
        {
            Button? extractBtn = null;
            extractBtn = CreateSidebarButton("✂ 抽出モードで開く ▾", () => ShowExtractPresetMenuForTagFile(extractBtn!));
            extractBtn.Margin = new Thickness(0, 4, 0, 0);
            extractBtn.ToolTip = "抽出プリセットを選んで、このファイルを抽出モードで開きます（ファイルは移動しません）";
            LeftSidebar.Children.Add(extractBtn);

            var addTagBtn = CreateSidebarButton("+ タグを追加", () => OpenTagPickerForCurrentFile());
            addTagBtn.Margin = new Thickness(0, 4, 0, 0);
            LeftSidebar.Children.Add(addTagBtn);
        }

        // プリセット管理ボタンもこのペインの見出しにあるので、ファイルを開いていなくても常に出す
        BuildTagPresetQuickPane();
        AddSidebarSeparator();

        if (_archivePath != null)
        {
            BuildInlineTagCheckboxArea();

            AddSidebarSeparator();
        }

        var tagManagerBtn = CreateSidebarButton("🏷 タグ管理", () => OpenTagManagerDialog());
        tagManagerBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(tagManagerBtn);

        AddSidebarSeparator();

        var addBtn = CreateSidebarButton("📂 フォルダを追加", () => AddTagSourceFolder());
        addBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(addBtn);

        AddSidebarSeparator();

        // Source folders — チェックで有効/無効を切り替え、再帰的に対象フォルダとして扱う
        AddSidebarLabel("ソースフォルダ");

        if (_tagSourceFolders.Count > 0)
        {
            var toggleAllRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var enableAllBtn = CreateSidebarButton("すべて有効", () =>
            {
                _tagDisabledFolders.Clear();
                SaveStateOnly();
                RebuildSidebar();
            });
            enableAllBtn.Padding = new Thickness(6, 2, 6, 2);
            toggleAllRow.Children.Add(enableAllBtn);

            var disableAllBtn = CreateSidebarButton("すべて無効", () =>
            {
                _tagDisabledFolders = [.. _tagSourceFolders];
                SaveStateOnly();
                RebuildSidebar();
            });
            disableAllBtn.Padding = new Thickness(6, 2, 6, 2);
            disableAllBtn.Margin = new Thickness(4, 0, 0, 0);
            toggleAllRow.Children.Add(disableAllBtn);

            LeftSidebar.Children.Add(toggleAllRow);
        }

        foreach (var folder in _tagSourceFolders)
        {
            var f = folder;
            var block = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

            var cb = new System.Windows.Controls.CheckBox
            {
                Content = new TextBlock
                {
                    Text = f,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Theme.TextBrush,
                    FontFamily = new FontFamily(Theme.FontFamily),
                    FontSize = 13
                },
                ToolTip = f,
                IsChecked = !_tagDisabledFolders.Contains(f)
            };
            cb.Checked += (_, _) => { _tagDisabledFolders.Remove(f); SaveStateOnly(); };
            cb.Unchecked += (_, _) => { if (!_tagDisabledFolders.Contains(f)) _tagDisabledFolders.Add(f); SaveStateOnly(); };
            block.Children.Add(cb);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 2, 0, 0) };

            var openInExplorerBtn = CreateSidebarButton("📂", () => OpenFolderInExplorer(f));
            openInExplorerBtn.Padding = new Thickness(6, 0, 6, 0);
            openInExplorerBtn.ToolTip = "エクスプローラーで開く";
            btnRow.Children.Add(openInExplorerBtn);

            var moveUpBtn = CreateSidebarButton("▲", () => MoveTagSourceFolder(f, -1));
            moveUpBtn.Padding = new Thickness(6, 0, 6, 0);
            moveUpBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(moveUpBtn);

            var moveDownBtn = CreateSidebarButton("▼", () => MoveTagSourceFolder(f, 1));
            moveDownBtn.Padding = new Thickness(6, 0, 6, 0);
            moveDownBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(moveDownBtn);

            var removeBtn = CreateSidebarButton("×", () =>
            {
                _tagSourceFolders.Remove(f);
                _tagDisabledFolders.Remove(f);
                SaveStateOnly();
                RebuildSidebar();
            });
            removeBtn.Padding = new Thickness(6, 0, 6, 0);
            removeBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(removeBtn);

            block.Children.Add(btnRow);
            LeftSidebar.Children.Add(block);
        }

        var randomBtn = CreateSidebarButton("🎲 有効フォルダからランダム", () => OpenRandomFromActiveTagFolders());
        randomBtn.Margin = new Thickness(0, 8, 0, 0);
        LeftSidebar.Children.Add(randomBtn);

        BuildMoveFolderSection("TagMoveGroup", _tagMoveFolders, _tagMoveTargetFolder,
            f => _tagMoveTargetFolder = f, AddTagMoveFolder, RemoveTagMoveFolder);

        RebuildTagSearchChips();
        RebuildTagFileListPanel();
    }

    /// <summary>
    /// 動画タグモードの左サイドバー。BuildTagSidebar()とほぼ同じ構成だが、対象は_videoPath（再生中の動画）、
    /// タグの付け外し・作品名編集はCurrentTagDomain（Video）経由で別テーブルに書き込まれる。
    /// </summary>
    private void BuildTagVideoSidebar()
    {
        if (_videoPath != null)
        {
            var addTagBtn = CreateSidebarButton("+ タグを追加", () => OpenTagPickerForCurrentFile());
            addTagBtn.Margin = new Thickness(0, 4, 0, 0);
            LeftSidebar.Children.Add(addTagBtn);
        }

        // プリセット管理ボタンもこのペインの見出しにあるので、ファイルを開いていなくても常に出す
        BuildTagPresetQuickPane();
        AddSidebarSeparator();

        if (_videoPath != null)
        {
            BuildInlineTagCheckboxArea();

            AddSidebarSeparator();
        }

        var tagManagerBtn = CreateSidebarButton("🏷 タグ管理", () => OpenTagManagerDialog());
        tagManagerBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(tagManagerBtn);

        AddSidebarSeparator();

        var addBtn = CreateSidebarButton("📂 フォルダを追加", () => AddTagVideoSourceFolder());
        addBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(addBtn);

        AddSidebarSeparator();

        AddSidebarLabel("ソースフォルダ（動画専用）");

        if (_tagVideoSourceFolders.Count > 0)
        {
            var toggleAllRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var enableAllBtn = CreateSidebarButton("すべて有効", () =>
            {
                _tagVideoDisabledFolders.Clear();
                SaveStateOnly();
                RebuildSidebar();
            });
            enableAllBtn.Padding = new Thickness(6, 2, 6, 2);
            toggleAllRow.Children.Add(enableAllBtn);

            var disableAllBtn = CreateSidebarButton("すべて無効", () =>
            {
                _tagVideoDisabledFolders = [.. _tagVideoSourceFolders];
                SaveStateOnly();
                RebuildSidebar();
            });
            disableAllBtn.Padding = new Thickness(6, 2, 6, 2);
            disableAllBtn.Margin = new Thickness(4, 0, 0, 0);
            toggleAllRow.Children.Add(disableAllBtn);

            LeftSidebar.Children.Add(toggleAllRow);
        }

        foreach (var folder in _tagVideoSourceFolders)
        {
            var f = folder;
            var block = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

            var cb = new System.Windows.Controls.CheckBox
            {
                Content = new TextBlock
                {
                    Text = f,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Theme.TextBrush,
                    FontFamily = new FontFamily(Theme.FontFamily),
                    FontSize = 13
                },
                ToolTip = f,
                IsChecked = !_tagVideoDisabledFolders.Contains(f)
            };
            cb.Checked += (_, _) => { _tagVideoDisabledFolders.Remove(f); SaveStateOnly(); };
            cb.Unchecked += (_, _) => { if (!_tagVideoDisabledFolders.Contains(f)) _tagVideoDisabledFolders.Add(f); SaveStateOnly(); };
            block.Children.Add(cb);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 2, 0, 0) };

            var openInExplorerBtn = CreateSidebarButton("📂", () => OpenFolderInExplorer(f));
            openInExplorerBtn.Padding = new Thickness(6, 0, 6, 0);
            openInExplorerBtn.ToolTip = "エクスプローラーで開く";
            btnRow.Children.Add(openInExplorerBtn);

            var moveUpBtn = CreateSidebarButton("▲", () => MoveTagVideoSourceFolder(f, -1));
            moveUpBtn.Padding = new Thickness(6, 0, 6, 0);
            moveUpBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(moveUpBtn);

            var moveDownBtn = CreateSidebarButton("▼", () => MoveTagVideoSourceFolder(f, 1));
            moveDownBtn.Padding = new Thickness(6, 0, 6, 0);
            moveDownBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(moveDownBtn);

            var removeBtn = CreateSidebarButton("×", () =>
            {
                _tagVideoSourceFolders.Remove(f);
                _tagVideoDisabledFolders.Remove(f);
                SaveStateOnly();
                RebuildSidebar();
            });
            removeBtn.Padding = new Thickness(6, 0, 6, 0);
            removeBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(removeBtn);

            block.Children.Add(btnRow);
            LeftSidebar.Children.Add(block);
        }

        var randomBtn = CreateSidebarButton("🎲 有効フォルダからランダム", () => OpenRandomFromActiveTagVideoFolders());
        randomBtn.Margin = new Thickness(0, 8, 0, 0);
        LeftSidebar.Children.Add(randomBtn);

        BuildMoveFolderSection("TagVideoMoveGroup", _tagVideoMoveFolders, _tagVideoMoveTargetFolder,
            f => _tagVideoMoveTargetFolder = f, AddTagVideoMoveFolder, RemoveTagVideoMoveFolder);

        RebuildTagVideoSearchChips();
        RebuildTagVideoFileListPanel();
    }

    private void RebuildTagSearchChips()
    {
        TagSearchChipsPanel.Children.Clear();
        if (_tagSearchTagIds.Count == 0)
        {
            TagSearchChipsPanel.Children.Add(new TextBlock
            {
                Text = "(すべて)",
                Foreground = Theme.SubtextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 12
            });
            return;
        }

        var allTags = TagRepository.GetAllTags().ToDictionary(t => t.Id);
        foreach (var tagId in _tagSearchTagIds)
        {
            if (!allTags.TryGetValue(tagId, out var tag)) continue;

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            var bgColor = string.IsNullOrEmpty(tag.Color) ? Theme.PanelColor : (Color)ColorConverter.ConvertFromString(tag.Color)!;
            var bgBrush = new SolidColorBrush(bgColor);
            var fgBrush = ContrastForeground(bgBrush);
            var pill = new Border
            {
                Background = bgBrush,
                BorderBrush = Theme.TagChipOutlineBrush(bgColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = tag.Name, Foreground = fgBrush, FontFamily = new FontFamily(Theme.FontFamily), FontSize = 12 }
            };
            row.Children.Add(pill);

            var id = tagId;
            var removeBtn = CreateSidebarButton("×", () =>
            {
                _tagSearchTagIds.Remove(id);
                RebuildTagSearchChips();
            });
            removeBtn.Margin = new Thickness(4, 0, 0, 0);
            removeBtn.Padding = new Thickness(4, 0, 4, 0);
            row.Children.Add(removeBtn);

            TagSearchChipsPanel.Children.Add(row);
        }
    }

    private void BtnTagSearchPickTags_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TagPickerDialog(_tagSearchTagIds, enforceRequiredCategories: false,
            _tagPickerDialogWidth, _tagPickerDialogHeight) { Owner = this };
        var result = dlg.ShowDialog();
        _tagPickerDialogWidth = dlg.Width;
        _tagPickerDialogHeight = dlg.Height;
        SaveStateOnly();
        if (result != true) return;
        _tagSearchTagIds = [.. dlg.SelectedTagIds];
        RebuildTagSearchChips();
    }

    private void TxtTagSearchText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ExecuteTagSearch();
    }

    private void BtnExecuteTagSearch_Click(object sender, RoutedEventArgs e) => ExecuteTagSearch();

    private void BtnResetTagSearch_Click(object sender, RoutedEventArgs e)
    {
        _tagSearchTagIds = [];
        TxtTagSearchText.Clear();
        RbTagSearchOr.IsChecked = true;
        ChkSearchNoTags.IsChecked = false;
        ChkSearchHasTags.IsChecked = false;
        ChkSearchNoTitle.IsChecked = false;
        ChkSearchHasTitle.IsChecked = false;
        RebuildTagSearchChips();
        SaveStateOnly();
    }

    /// <summary>「未設定」「設定済み」チェックボックスは同時に2つとも意味を持たないので、片方を付けたら他方を外す。</summary>
    private void TagFilterCheckbox_Click(object sender, RoutedEventArgs e)
    {
        if (sender == ChkSearchNoTags && ChkSearchNoTags.IsChecked == true) ChkSearchHasTags.IsChecked = false;
        else if (sender == ChkSearchHasTags && ChkSearchHasTags.IsChecked == true) ChkSearchNoTags.IsChecked = false;
        else if (sender == ChkSearchNoTitle && ChkSearchNoTitle.IsChecked == true) ChkSearchHasTitle.IsChecked = false;
        else if (sender == ChkSearchHasTitle && ChkSearchHasTitle.IsChecked == true) ChkSearchNoTitle.IsChecked = false;
        SaveStateOnly();
    }

    private void TagSearchRadio_Checked(object sender, RoutedEventArgs e)
    {
        // InitializeComponent()中のXAML既定値設定や、起動時のLoadConfigToState()での復元による発火時は
        // まだ_modeがSwitchMode()で確定していないため、ここでSaveStateOnly()するとLastModeが「browse」で
        // 上書き保存されてしまう。設定読み込み中は無視する。
        if (_config == null || _loadingConfig) return;
        SaveStateOnly();
    }

    private void TxtTagSearchText_LostFocus(object sender, RoutedEventArgs e) => SaveStateOnly();

    private void BtnClearTagSearchText_Click(object sender, RoutedEventArgs e)
    {
        TxtTagSearchText.Clear();
        SaveStateOnly();
    }

    // ======== TAG VIDEO 検索UI（画像タグと同じ構成、別テーブル・別状態） ========

    private void RebuildTagVideoSearchChips()
    {
        TagVideoSearchChipsPanel.Children.Clear();
        if (_tagVideoSearchTagIds.Count == 0)
        {
            TagVideoSearchChipsPanel.Children.Add(new TextBlock
            {
                Text = "(すべて)",
                Foreground = Theme.SubtextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 12
            });
            return;
        }

        var allTags = TagRepository.GetAllTags(TagDomain.Video).ToDictionary(t => t.Id);
        foreach (var tagId in _tagVideoSearchTagIds)
        {
            if (!allTags.TryGetValue(tagId, out var tag)) continue;

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            var bgColor = string.IsNullOrEmpty(tag.Color) ? Theme.PanelColor : (Color)ColorConverter.ConvertFromString(tag.Color)!;
            var bgBrush = new SolidColorBrush(bgColor);
            var fgBrush = ContrastForeground(bgBrush);
            var pill = new Border
            {
                Background = bgBrush,
                BorderBrush = Theme.TagChipOutlineBrush(bgColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = tag.Name, Foreground = fgBrush, FontFamily = new FontFamily(Theme.FontFamily), FontSize = 12 }
            };
            row.Children.Add(pill);

            var id = tagId;
            var removeBtn = CreateSidebarButton("×", () =>
            {
                _tagVideoSearchTagIds.Remove(id);
                RebuildTagVideoSearchChips();
            });
            removeBtn.Margin = new Thickness(4, 0, 0, 0);
            removeBtn.Padding = new Thickness(4, 0, 4, 0);
            row.Children.Add(removeBtn);

            TagVideoSearchChipsPanel.Children.Add(row);
        }
    }

    private void BtnTagVideoSearchPickTags_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TagPickerDialog(_tagVideoSearchTagIds, enforceRequiredCategories: false,
            _tagPickerDialogWidth, _tagPickerDialogHeight, TagDomain.Video) { Owner = this };
        var result = dlg.ShowDialog();
        _tagPickerDialogWidth = dlg.Width;
        _tagPickerDialogHeight = dlg.Height;
        SaveStateOnly();
        if (result != true) return;
        _tagVideoSearchTagIds = [.. dlg.SelectedTagIds];
        RebuildTagVideoSearchChips();
    }

    private void TxtTagVideoSearchText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ExecuteTagVideoSearch();
    }

    private void BtnExecuteTagVideoSearch_Click(object sender, RoutedEventArgs e) => ExecuteTagVideoSearch();

    private void BtnResetTagVideoSearch_Click(object sender, RoutedEventArgs e)
    {
        _tagVideoSearchTagIds = [];
        TxtTagVideoSearchText.Clear();
        RbTagVideoSearchOr.IsChecked = true;
        ChkSearchVideoNoTags.IsChecked = false;
        ChkSearchVideoHasTags.IsChecked = false;
        ChkSearchVideoNoTitle.IsChecked = false;
        ChkSearchVideoHasTitle.IsChecked = false;
        RebuildTagVideoSearchChips();
        SaveStateOnly();
    }

    private void TagVideoFilterCheckbox_Click(object sender, RoutedEventArgs e)
    {
        if (sender == ChkSearchVideoNoTags && ChkSearchVideoNoTags.IsChecked == true) ChkSearchVideoHasTags.IsChecked = false;
        else if (sender == ChkSearchVideoHasTags && ChkSearchVideoHasTags.IsChecked == true) ChkSearchVideoNoTags.IsChecked = false;
        else if (sender == ChkSearchVideoNoTitle && ChkSearchVideoNoTitle.IsChecked == true) ChkSearchVideoHasTitle.IsChecked = false;
        else if (sender == ChkSearchVideoHasTitle && ChkSearchVideoHasTitle.IsChecked == true) ChkSearchVideoNoTitle.IsChecked = false;
        SaveStateOnly();
    }

    private void TagVideoSearchRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_config == null || _loadingConfig) return;
        SaveStateOnly();
    }

    private void TxtTagVideoSearchText_LostFocus(object sender, RoutedEventArgs e) => SaveStateOnly();

    private void BtnClearTagVideoSearchText_Click(object sender, RoutedEventArgs e)
    {
        TxtTagVideoSearchText.Clear();
        SaveStateOnly();
    }

    // リスト作成・検索・並べ替えの非同期処理を、直前の実行と差し替える時にキャンセルするためのトークン
    private CancellationTokenSource? _tagListCts;

    /// <summary>
    /// 有効フォルダ内の候補ファイルを、現在のタグ検索条件（_tagSearchTagIds＋AND/OR）、
    /// タグ/作品名の設定有無、文字列（ファイル名／作品名）で絞り込む。ソート変更・ランダム選択からも共通で使う。
    /// フォルダ走査・DB照合はバックグラウンドスレッドで行い、UIをブロックしない。
    /// 列挙時に取得したサイズ・更新日時をそのまま使い回すので、大量件数でもファイルへの再アクセスをしない。
    /// </summary>
    private async Task<List<string>> ComputeTagSearchResultsAsync(CancellationToken ct)
    {
        var candidates = await BuildTagFileEntriesAsync(ct);
        var text = TxtTagSearchText.Text.Trim();
        var keywords = SplitSearchKeywords(text);
        var requireNoTags = ChkSearchNoTags.IsChecked == true;
        var requireHasTags = ChkSearchHasTags.IsChecked == true;
        var requireNoTitle = ChkSearchNoTitle.IsChecked == true;
        var requireHasTitle = ChkSearchHasTitle.IsChecked == true;

        if (_tagSearchTagIds.Count == 0 && string.IsNullOrEmpty(text) &&
            !requireNoTags && !requireHasTags && !requireNoTitle && !requireHasTitle)
            return [.. candidates.Select(c => c.Path)];

        var matchAll = RbTagSearchAnd.IsChecked == true;
        var tagIds = _tagSearchTagIds;

        return await Task.Run(() =>
        {
            // 作品名参照用に全FileEntriesを取得。タグ未設定/設定済み判定用に「タグが1つでもある」集合も取得。
            var allEntries = TagRepository.GetFileEntriesMatchingTags([], false);
            var anyTagSet = (requireNoTags || requireHasTags) ? TagRepository.GetFileEntriesWithAnyTag() : null;
            var tagMatchSet = (tagIds.Count > 0 && !requireNoTags)
                ? (HashSet<(string, long, long)>?)[.. TagRepository.GetFileEntriesMatchingTags(tagIds, matchAll).Keys]
                : null;

            var results = new List<string>();
            foreach (var entry in candidates)
            {
                ct.ThrowIfCancellationRequested();

                var key = (entry.Path, entry.Size, entry.Ticks);
                allEntries.TryGetValue(key, out var workTitle);

                if (requireNoTags && anyTagSet!.Contains(key)) continue;
                if (requireHasTags && !anyTagSet!.Contains(key)) continue;
                if (tagMatchSet != null && !tagMatchSet.Contains(key)) continue;

                bool hasTitle = !string.IsNullOrEmpty(workTitle);
                if (requireNoTitle && hasTitle) continue;
                if (requireHasTitle && !hasTitle) continue;

                if (keywords.Length > 0 &&
                    !MatchesAllKeywords(keywords, Path.GetFileNameWithoutExtension(entry.Path), workTitle)) continue;

                results.Add(entry.Path);
            }
            return results;
        }, ct);
    }

    /// <summary>検索テキストを半角/全角スペースで区切ってキーワードに分割する（AND検索用）。</summary>
    private static string[] SplitSearchKeywords(string text) =>
        text.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>全キーワードが、それぞれファイル名か作品名のいずれかに含まれるか。</summary>
    private static bool MatchesAllKeywords(string[] keywords, string fileName, string? workTitle) =>
        keywords.All(k => fileName.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                          (!string.IsNullOrEmpty(workTitle) && workTitle.Contains(k, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// 検索実行はリストを更新するだけで、開いているファイルは閉じない・新たに何かを開くこともしない。
    /// 開いているファイルが新しい結果に含まれていればその位置を選択状態にし、含まれていなければ選択なしにする。
    /// </summary>
    private async void ExecuteTagSearch()
    {
        _tagListCts?.Cancel();
        _tagListCts = new CancellationTokenSource();
        var ct = _tagListCts.Token;

        TxtTagFileListHeader.Text = "検索中...";
        SetStatus("検索しています...");

        List<string> results;
        try
        {
            results = await ComputeTagSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagFileList = results;
        _tagFileIndex = _archivePath != null ? _tagFileList.IndexOf(_archivePath) : -1;

        SetStatus(_tagFileList.Count > 0 ? $"検索結果: {_tagFileList.Count:N0}件" : "検索結果が見つかりません");
        UpdateNavigation();
        RebuildSidebar();
    }

    /// <summary>ソート条件変更時、現在の検索条件を保ったまま_tagFileListを作り直す。</summary>
    /// <summary>
    /// ソート条件変更（ランダム含む）時、リストを並べ替えるだけで開いているファイルは閉じない・新たに何も開かない。
    /// 開いているファイルが新しい並びにまだ含まれていればその位置を選択状態にする。
    /// </summary>
    private async void RebuildTagFileListForSort()
    {
        _tagListCts?.Cancel();
        _tagListCts = new CancellationTokenSource();
        var ct = _tagListCts.Token;

        TxtTagFileListHeader.Text = "並べ替え中...";

        List<string> results;
        try
        {
            results = await ComputeTagSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagFileList = results;
        _tagFileIndex = _archivePath != null ? _tagFileList.IndexOf(_archivePath) : -1;
        UpdateNavigation();
        RebuildSidebar();
    }

    // _tagFileList の参照が変わっていなければ、パネルは既にそのリストの内容を反映している
    private List<string>? _tagFileListPanelBuiltFor;
    private bool _suppressTagFileListSelection;

    private sealed record TagChipViewModel(string Name, System.Windows.Media.Brush Background, System.Windows.Media.Brush Foreground, System.Windows.Media.Brush Border);

    private sealed record TagFileListItem(string Path, Func<string?> GetCurrentPath)
    {
        public string FileName => System.IO.Path.GetFileName(Path);

        /// <summary>選択状態とは独立して、今メインビューに開いているファイルかどうか。</summary>
        public Visibility IsCurrentlyOpenVisibility =>
            string.Equals(Path, GetCurrentPath(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

        public string FileSizeText
        {
            get
            {
                var identity = GetFileIdentity(Path);
                return identity == null ? "" : FormatSize(identity.Value.Size);
            }
        }

        public string? WorkTitle
        {
            get
            {
                var identity = GetFileIdentity(Path);
                if (identity == null) return null;
                var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks);
                return entry?.WorkTitle;
            }
        }

        public System.Windows.Visibility WorkTitleVisibility =>
            string.IsNullOrEmpty(WorkTitle) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        /// <summary>
        /// 表示される行だけがバインディング評価時にDBを引くので（ListBoxの仮想化任せ）、
        /// 全件事前計算はしない。編集直後も常に最新のタグを反映する。
        /// </summary>
        public List<TagChipViewModel> Tags
        {
            get
            {
                var identity = GetFileIdentity(Path);
                if (identity == null) return [];
                var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks);
                if (entry == null) return [];

                return [.. TagRepository.GetTagsForFile(entry.Id).Select(t =>
                {
                    var bgColor = string.IsNullOrEmpty(t.Color)
                        ? Theme.PanelColor
                        : (Color)ColorConverter.ConvertFromString(t.Color)!;
                    var bg = new SolidColorBrush(bgColor);
                    return new TagChipViewModel(t.Name, bg, ContrastForeground(bg), Theme.TagChipOutlineBrush(bgColor));
                })];
            }
        }
    }

    /// <summary>
    /// 右サイドバーに現在の_tagFileList（ランダム選択・ソート変更・検索結果などで作られたファイル一覧）を表示する。
    /// ListBoxのUI仮想化（表示領域に映っている行だけ実体化）を使うので、数万件でも全件そのまま渡せる。
    /// クリックで直接そのファイルへジャンプできる。
    /// forceRefreshContent: タグ付け・作品名変更など、_tagFileList自体（並び順）は変わらないがファイル名/タグ表示だけ
    /// 更新したい場合にtrueを指定する。並び順（_tagFileListの中身の順序）には触れない。
    /// </summary>
    /// <summary>
    /// 選択（複数選択して右クリックで一括操作するための単なる選択状態）と「今開いているファイル」は別概念にする。
    /// リビルドのたびに選択を現在のファイルへ同期すると、複数選択して右クリックしようとした矢先に
    /// 何かの拍子でリビルドが走り選択が消えてしまうため、ここでは同期しない
    /// （「☑ 現在のファイルを選択」ボタンで明示的に同期する）。
    /// </summary>
    private void RebuildTagFileListPanel(bool forceRefreshContent = false)
    {
        if (forceRefreshContent || !ReferenceEquals(_tagFileListPanelBuiltFor, _tagFileList))
        {
            var panelSw = System.Diagnostics.Stopwatch.StartNew();
            // 表示だけの更新（タグ付け・貼り付け直後など）では複数選択をそのまま残し、続けて操作できるようにする
            var selectedPaths = forceRefreshContent
                ? TagFileListPanel.SelectedItems.Cast<TagFileListItem>().Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            _suppressTagFileListSelection = true;
            var items = _tagFileList.Select(p => new TagFileListItem(p, () => _archivePath)).ToList();
            TagFileListPanel.ItemsSource = items;
            if (selectedPaths is { Count: > 0 })
                RestoreListSelection(TagFileListPanel, items.Where(i => selectedPaths.Contains(i.Path)));
            _tagFileListPanelBuiltFor = _tagFileList;
            _suppressTagFileListSelection = false;
            TagScanLog($"[TagScan] 右サイドバー一覧の描画完了（{_tagFileList.Count:N0}件, 経過{panelSw.Elapsed.TotalSeconds:F1}秒）");
        }

        UpdateTagFileListHeaderText();
    }

    /// <summary>
    /// 一覧を作り直した後に選択を戻す。タッチモードの一覧は単一選択で、単一選択中にSelectedItemsを変更すると
    /// 例外になるため、その場合はSelectedItemで1件だけ戻す。
    /// </summary>
    private static void RestoreListSelection(System.Windows.Controls.ListBox list, IEnumerable<object> items)
    {
        if (list.SelectionMode == System.Windows.Controls.SelectionMode.Single)
        {
            list.SelectedItem = items.FirstOrDefault();
            return;
        }
        foreach (var item in items)
            list.SelectedItems.Add(item);
    }

    private void UpdateTagFileListHeaderText()
    {
        var selectedCount = TagFileListPanel.SelectedItems.Count;
        TxtTagFileListHeader.Text = _tagFileList.Count == 0 ? "ファイル一覧"
            : selectedCount > 1 ? $"ファイル一覧（{_tagFileList.Count:N0}件 / {selectedCount}件選択中）"
            : $"ファイル一覧（{_tagFileList.Count:N0}件）";
    }

    private void TagFileListPanel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTagFileListSelection) return;
        UpdateTagFileListHeaderText();
    }

    /// <summary>ダブルクリックしたファイルを開く。選択だけでは開かない（複数選択して一括操作できるようにするため）。</summary>
    private void TagFileListPanel_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_touchMode) return; // タッチモードは1タップで開く（TouchList_Up）。2回目のタップで開き直さない
        OpenTagFileFromList(TagFileListPanel.SelectedIndex);
    }

    private void OpenTagFileFromList(int idx)
    {
        if (idx < 0 || idx >= _tagFileList.Count) return;
        _tagFileIndex = idx;
        LoadArchive(_tagFileList[idx]); // グリッド表示に戻す（ズーム状態を引き継がない）
    }

    private void BtnOpenTopTagFile_Click(object sender, RoutedEventArgs e)
    {
        if (_tagFileList.Count == 0) return;
        _tagFileIndex = 0;
        LoadArchive(_tagFileList[0]); // 一覧からの選択はグリッド表示に戻す
        TagFileListPanel.SelectedIndex = 0;
        if (TagFileListPanel.Items.Count > 0)
            TagFileListPanel.ScrollIntoView(TagFileListPanel.Items[0]);
    }

    /// <summary>今開いているファイルだけを一覧上で選択状態にする（複数選択とは独立した明示的な同期操作）。</summary>
    private void BtnSelectCurrentTagFile_Click(object sender, RoutedEventArgs e)
    {
        if (_archivePath == null) return;
        var idx = _tagFileList.IndexOf(_archivePath);
        if (idx < 0) return;
        TagFileListPanel.SelectedIndex = idx;
        TagFileListPanel.ScrollIntoView(TagFileListPanel.Items[idx]);
    }

    /// <summary>右クリックメニューから、選択中の全ファイルへ同じタグ変更を一括適用する。</summary>
    private void BtnBulkEditTagFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagFileListPanel.SelectedItems.Cast<TagFileListItem>().Select(i => i.Path).ToList();
        BulkEditTagsForFiles(paths, TagDomain.Image);
    }

    /// <summary>右クリックメニューから、選択中の全ファイルをまとめてゴミ箱へ移動する。</summary>
    private void BtnBulkDeleteTagFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagFileListPanel.SelectedItems.Cast<TagFileListItem>().Select(i => i.Path).ToList();
        BulkDeleteTagFiles(paths);
    }

    /// <summary>右クリックメニューを開くたびに、選択数とコピー済みタグの有無からコピー/貼り付け項目の有効状態を決める。</summary>
    private void TagFileListContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        UpdateTagClipboardMenuItems(MenuCopyTagFileTags, MenuPasteTagFileTags, TagFileListPanel.SelectedItems.Count, TagDomain.Image);
        MenuOpenTagFileInExplorer.IsEnabled = TagFileListPanel.SelectedItems.Count == 1;
        MenuOpenTagFileWithDefault.IsEnabled = TagFileListPanel.SelectedItems.Count == 1;
        var paths = TagFileListPanel.SelectedItems.Cast<TagFileListItem>().Select(i => i.Path).ToList();
        BuildTagPresetPasteSubmenu(MenuPasteTagPresetFiles, paths, TagDomain.Image);
        BuildMoveFilesSubmenu(MenuMoveTagFiles, paths.Count,
            _tagMoveFolders.Select(f => (f, f, false)),
            (folder, _) => BulkMoveTagFiles(paths, folder));
    }

    /// <summary>右クリックメニューから、1件だけ選択しているファイルを既定のプログラムで開く。</summary>
    private void BtnOpenTagFileWithDefault_Click(object sender, RoutedEventArgs e)
    {
        if (TagFileListPanel.SelectedItems.Count != 1) return;
        OpenWithDefaultProgram(((TagFileListItem)TagFileListPanel.SelectedItems[0]!).Path);
    }

    /// <summary>右クリックメニューから、1件だけ選択しているファイルをエクスプローラーで選択状態にして開く。</summary>
    private void BtnOpenTagFileInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (TagFileListPanel.SelectedItems.Count != 1) return;
        OpenFileLocationInExplorer(((TagFileListItem)TagFileListPanel.SelectedItems[0]!).Path);
    }

    /// <summary>右クリックメニューから、1件だけ選択しているファイルのタグを控える。</summary>
    private void BtnCopyTagFileTags_Click(object sender, RoutedEventArgs e)
    {
        if (TagFileListPanel.SelectedItems.Count != 1) return;
        CopyTagsFromFile(((TagFileListItem)TagFileListPanel.SelectedItems[0]!).Path, TagDomain.Image);
    }

    /// <summary>右クリックメニューから、控えておいたタグを選択中の全ファイルへ追加する。</summary>
    private void BtnPasteTagFileTags_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagFileListPanel.SelectedItems.Cast<TagFileListItem>().Select(i => i.Path).ToList();
        PasteTagsToFiles(paths, TagDomain.Image);
    }

    /// <summary>
    /// チェックが入っている（無効リストに無い）タグモードのソースフォルダを重複・親子関係を除去した上で返す。
    /// 同じフォルダを2つ登録した場合や、親フォルダとそのサブフォルダを両方チェックした場合に
    /// 同じファイルを何度もスキャンしてしまう（重い・遅い）のを防ぐ。
    /// </summary>
    private List<string> GetActiveTagFolders() =>
        DedupeNestedFolders(_tagSourceFolders.Where(f => !_tagDisabledFolders.Contains(f)));

    /// <summary>フォルダ一覧から重複と、他のフォルダのサブフォルダになっているものを除く（同じファイルを何度も走査しないように）。</summary>
    private static List<string> DedupeNestedFolders(IEnumerable<string> folders)
    {
        var normalized = folders
            .Select(f => { try { return Path.GetFullPath(f).TrimEnd('\\', '/'); } catch { return null; } })
            .Where(f => f != null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<string>();
        foreach (var folder in normalized)
        {
            bool coveredByAnother = normalized.Any(other =>
                !string.Equals(other, folder, StringComparison.OrdinalIgnoreCase) &&
                folder!.StartsWith(other + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!coveredByAnother) result.Add(folder!);
        }
        return result;
    }

    /// <summary>ファイル列挙時に読んだサイズ・更新日時・作成日時を保持し、後段で再アクセスしないようにする。</summary>
    private readonly record struct TagFileEntry(string Path, long Size, long Ticks, DateTime Created);

    // デバッグ用ログファイル。Debug.WriteLineはデバッガー未接続だと見えないため、ファイルに書き出す。
    private static readonly string TagScanLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".archive_viewer_v2_tagscan.log");

    private static void TagScanLog(string message)
    {
        try
        {
            File.AppendAllText(TagScanLogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}\n");
        }
        catch { }
    }

    private async Task<List<TagFileEntry>> BuildTagFileEntriesAsync(CancellationToken ct)
    {
        var folders = GetActiveTagFolders();
        var sort = _folderSort;
        var sortDir = _folderSortDir;

        var entries = await Task.Run(async () =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            var list = new List<TagFileEntry>();
            int scanned = 0;
            int folderIdx = 0;
            string currentFolder = "";
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // メインループが単発の重いI/O（応答の無いネットワークドライブ等）で止まっていても、
            // 10秒ごとに「今どこにいるか」を出す独立したハートビート。
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeatTask = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(10000, heartbeatCts.Token);
                        TagScanLog(
                            $"[TagScan] 経過{stopwatch.Elapsed.TotalSeconds:F0}秒 現在: フォルダ{folderIdx}/{folders.Count} \"{currentFolder}\" {scanned:N0}件走査済み / {list.Count:N0}件該当");
                    }
                }
                catch (OperationCanceledException) { }
            }, heartbeatCts.Token);

            try
            {
                foreach (var folder in folders)
                {
                    folderIdx++;
                    currentFolder = folder;
                    ct.ThrowIfCancellationRequested();
                    TagScanLog($"[TagScan] フォルダ{folderIdx}/{folders.Count}開始: {folder}");

                    if (!Directory.Exists(folder))
                    {
                        TagScanLog($"[TagScan] フォルダが見つかりません（スキップ）: {folder}");
                        continue;
                    }

                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                    {
                        scanned++;
                        if (Theme.ArchiveExtensions.Contains(file.Extension.ToLowerInvariant()))
                            list.Add(new TagFileEntry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTime));

                        if (scanned % 1000 == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            var s = scanned; var m = list.Count; var fi = folderIdx; var fc = folders.Count;
                            Dispatcher.BeginInvoke(() =>
                                TxtTagFileListHeader.Text = $"リスト作成中... {s:N0}件走査 / {m:N0}件該当（フォルダ{fi}/{fc}）");
                        }
                    }
                    TagScanLog($"[TagScan] フォルダ{folderIdx}/{folders.Count}完了: {folder}（累計{scanned:N0}件走査 / {list.Count:N0}件該当）");
                }
            }
            finally
            {
                heartbeatCts.Cancel();
                try { await heartbeatTask; } catch { }
            }

            ct.ThrowIfCancellationRequested();

            Dispatcher.BeginInvoke(() => TxtTagFileListHeader.Text = $"並べ替え中...（{list.Count:N0}件）");
            TagScanLog($"[TagScan] 並べ替え開始（{sort}, {list.Count:N0}件）");
            var sortSw = System.Diagnostics.Stopwatch.StartNew();

            switch (sort)
            {
                case "name":
                    // Path.GetFileNameを比較のたびに呼ぶと比較回数(O(n log n))分だけ再パースが走るので、
                    // 1件につき1回だけ計算してからOrderByのキーとして使う。
                    list = [.. list.OrderBy(e => Path.GetFileName(e.Path), NaturalStringComparer.Instance)];
                    if (sortDir == "desc") list.Reverse();
                    break;
                case "date":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Ticks)] : [.. list.OrderByDescending(e => e.Ticks)];
                    break;
                case "created":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Created)] : [.. list.OrderByDescending(e => e.Created)];
                    break;
                case "size":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Size)] : [.. list.OrderByDescending(e => e.Size)];
                    break;
                case "random":
                    var rnd = new Random();
                    list = [.. list.OrderBy(_ => rnd.Next())];
                    break;
            }
            TagScanLog($"[TagScan] 並べ替え完了（経過{sortSw.Elapsed.TotalSeconds:F1}秒）");
            return list;
        }, ct);

        return entries;
    }

    /// <summary>有効なソースフォルダ横断で、現在の検索条件に合うアーカイブをランダムに1つ開く（ドライブをまたいでも可）。</summary>
    private async void OpenRandomFromActiveTagFolders()
    {
        _tagListCts?.Cancel();
        _tagListCts = new CancellationTokenSource();
        var ct = _tagListCts.Token;

        TxtTagFileListHeader.Text = "リスト作成中...";
        SetStatus("ソースフォルダを走査しています...");

        List<string> results;
        try
        {
            results = await ComputeTagSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagFileList = results;
        if (_tagFileList.Count == 0)
        {
            SetStatus("対象ファイルが見つかりません（有効なソースフォルダ・検索条件を確認してください）");
            TxtTagFileListHeader.Text = "ファイル一覧";
            RebuildTagFileListPanel();
            return;
        }

        _folderRoot = null;

        // 選んだファイルを1件目として表示する（一覧の途中の番号だと分かりづらいため）
        var pickedIdx = new Random().Next(_tagFileList.Count);
        var picked = _tagFileList[pickedIdx];
        _tagFileList.RemoveAt(pickedIdx);
        _tagFileList.Insert(0, picked);
        _tagFileIndex = 0;

        LoadArchive(picked);
    }

    // ======== TAG VIDEO 検索・一覧・スキャン（画像タグと同じ構成、別ソースフォルダ・別テーブル） ========

    private async Task<List<string>> ComputeTagVideoSearchResultsAsync(CancellationToken ct)
    {
        var candidates = await BuildTagVideoFileEntriesAsync(ct);
        var text = TxtTagVideoSearchText.Text.Trim();
        var keywords = SplitSearchKeywords(text);
        var requireNoTags = ChkSearchVideoNoTags.IsChecked == true;
        var requireHasTags = ChkSearchVideoHasTags.IsChecked == true;
        var requireNoTitle = ChkSearchVideoNoTitle.IsChecked == true;
        var requireHasTitle = ChkSearchVideoHasTitle.IsChecked == true;

        if (_tagVideoSearchTagIds.Count == 0 && string.IsNullOrEmpty(text) &&
            !requireNoTags && !requireHasTags && !requireNoTitle && !requireHasTitle)
            return [.. candidates.Select(c => c.Path)];

        var matchAll = RbTagVideoSearchAnd.IsChecked == true;
        var tagIds = _tagVideoSearchTagIds;

        return await Task.Run(() =>
        {
            var allEntries = TagRepository.GetFileEntriesMatchingTags([], false, TagDomain.Video);
            var anyTagSet = (requireNoTags || requireHasTags) ? TagRepository.GetFileEntriesWithAnyTag(TagDomain.Video) : null;
            var tagMatchSet = (tagIds.Count > 0 && !requireNoTags)
                ? (HashSet<(string, long, long)>?)[.. TagRepository.GetFileEntriesMatchingTags(tagIds, matchAll, TagDomain.Video).Keys]
                : null;

            var results = new List<string>();
            foreach (var entry in candidates)
            {
                ct.ThrowIfCancellationRequested();

                var key = (entry.Path, entry.Size, entry.Ticks);
                allEntries.TryGetValue(key, out var workTitle);

                if (requireNoTags && anyTagSet!.Contains(key)) continue;
                if (requireHasTags && !anyTagSet!.Contains(key)) continue;
                if (tagMatchSet != null && !tagMatchSet.Contains(key)) continue;

                bool hasTitle = !string.IsNullOrEmpty(workTitle);
                if (requireNoTitle && hasTitle) continue;
                if (requireHasTitle && !hasTitle) continue;

                if (keywords.Length > 0 &&
                    !MatchesAllKeywords(keywords, Path.GetFileNameWithoutExtension(entry.Path), workTitle)) continue;

                results.Add(entry.Path);
            }
            return results;
        }, ct);
    }

    /// <summary>
    /// 検索実行はリストを更新するだけで、再生中の動画は止めない・新たに何かを再生することもしない。
    /// 再生中のファイルが新しい結果に含まれていればその位置を選択状態にし、含まれていなければ選択なしにする。
    /// </summary>
    private async void ExecuteTagVideoSearch()
    {
        _tagVideoListCts?.Cancel();
        _tagVideoListCts = new CancellationTokenSource();
        var ct = _tagVideoListCts.Token;

        TxtTagVideoFileListHeader.Text = "検索中...";
        SetStatus("検索しています...");

        List<string> results;
        try
        {
            results = await ComputeTagVideoSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagVideoFileList = results;
        _tagVideoFileIndex = _videoPath != null ? _tagVideoFileList.IndexOf(_videoPath) : -1;

        SetStatus(_tagVideoFileList.Count > 0 ? $"検索結果: {_tagVideoFileList.Count:N0}件" : "検索結果が見つかりません");
        UpdateNavigation();
        RebuildSidebar();
    }

    /// <summary>ソート条件変更時、現在の検索条件を保ったまま_tagVideoFileListを作り直す。</summary>
    /// <summary>
    /// ソート条件変更（ランダム含む）時、リストを並べ替えるだけで再生中の動画は止めない・新たに何も再生しない。
    /// 再生中のファイルが新しい並びにまだ含まれていればその位置を選択状態にする。
    /// </summary>
    private async void RebuildTagVideoFileListForSort()
    {
        _tagVideoListCts?.Cancel();
        _tagVideoListCts = new CancellationTokenSource();
        var ct = _tagVideoListCts.Token;

        TxtTagVideoFileListHeader.Text = "並べ替え中...";

        List<string> results;
        try
        {
            results = await ComputeTagVideoSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagVideoFileList = results;
        _tagVideoFileIndex = _videoPath != null ? _tagVideoFileList.IndexOf(_videoPath) : -1;
        UpdateNavigation();
        RebuildSidebar();
    }

    // _tagVideoFileList の参照が変わっていなければ、パネルは既にそのリストの内容を反映している
    private List<string>? _tagVideoFileListPanelBuiltFor;
    private bool _suppressTagVideoFileListSelection;

    private sealed record TagVideoFileListItem(string Path, Func<string?> GetCurrentPath)
    {
        public string FileName => System.IO.Path.GetFileName(Path);

        /// <summary>選択状態とは独立して、今再生中の動画かどうか。</summary>
        public Visibility IsCurrentlyOpenVisibility =>
            string.Equals(Path, GetCurrentPath(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

        public string FileSizeText
        {
            get
            {
                var identity = GetFileIdentity(Path);
                return identity == null ? "" : FormatSize(identity.Value.Size);
            }
        }

        public string? WorkTitle
        {
            get
            {
                var identity = GetFileIdentity(Path);
                if (identity == null) return null;
                var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, TagDomain.Video);
                return entry?.WorkTitle;
            }
        }

        public System.Windows.Visibility WorkTitleVisibility =>
            string.IsNullOrEmpty(WorkTitle) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        public List<TagChipViewModel> Tags
        {
            get
            {
                var identity = GetFileIdentity(Path);
                if (identity == null) return [];
                var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, TagDomain.Video);
                if (entry == null) return [];

                return [.. TagRepository.GetTagsForFile(entry.Id, TagDomain.Video).Select(t =>
                {
                    var bgColor = string.IsNullOrEmpty(t.Color)
                        ? Theme.PanelColor
                        : (Color)ColorConverter.ConvertFromString(t.Color)!;
                    var bg = new SolidColorBrush(bgColor);
                    return new TagChipViewModel(t.Name, bg, ContrastForeground(bg), Theme.TagChipOutlineBrush(bgColor));
                })];
            }
        }
    }

    /// <summary>
    /// forceRefreshContent: タグ付けなど並び順は変わらないが表示だけ更新したい場合にtrue。
    /// 画像タグ版と同じく、選択（複数選択して右クリック一括操作用）は現在のファイルへ自動同期しない。
    /// </summary>
    private void RebuildTagVideoFileListPanel(bool forceRefreshContent = false)
    {
        if (forceRefreshContent || !ReferenceEquals(_tagVideoFileListPanelBuiltFor, _tagVideoFileList))
        {
            // 表示だけの更新（タグ付け・貼り付け直後など）では複数選択をそのまま残し、続けて操作できるようにする
            var selectedPaths = forceRefreshContent
                ? TagVideoFileListPanel.SelectedItems.Cast<TagVideoFileListItem>().Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            _suppressTagVideoFileListSelection = true;
            var items = _tagVideoFileList.Select(p => new TagVideoFileListItem(p, () => _videoPath)).ToList();
            TagVideoFileListPanel.ItemsSource = items;
            if (selectedPaths is { Count: > 0 })
                RestoreListSelection(TagVideoFileListPanel, items.Where(i => selectedPaths.Contains(i.Path)));
            _tagVideoFileListPanelBuiltFor = _tagVideoFileList;
            _suppressTagVideoFileListSelection = false;
        }

        UpdateTagVideoFileListHeaderText();
    }

    private void UpdateTagVideoFileListHeaderText()
    {
        var selectedCount = TagVideoFileListPanel.SelectedItems.Count;
        TxtTagVideoFileListHeader.Text = _tagVideoFileList.Count == 0 ? "ファイル一覧"
            : selectedCount > 1 ? $"ファイル一覧（{_tagVideoFileList.Count:N0}件 / {selectedCount}件選択中）"
            : $"ファイル一覧（{_tagVideoFileList.Count:N0}件）";
    }

    private void TagVideoFileListPanel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTagVideoFileListSelection) return;
        UpdateTagVideoFileListHeaderText();
    }

    /// <summary>ダブルクリックした動画を再生する。選択だけでは再生しない（複数選択して一括操作できるようにするため）。</summary>
    private void TagVideoFileListPanel_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_touchMode) return; // タッチモードは1タップで開く（TouchList_Up）。2回目のタップで開き直さない
        OpenTagVideoFileFromList(TagVideoFileListPanel.SelectedIndex);
    }

    private void OpenTagVideoFileFromList(int idx)
    {
        if (idx < 0 || idx >= _tagVideoFileList.Count) return;
        _tagVideoFileIndex = idx;
        PlayVideo(_tagVideoFileList[idx], trackSiblings: false);
    }

    private void BtnOpenTopTagVideoFile_Click(object sender, RoutedEventArgs e)
    {
        if (_tagVideoFileList.Count == 0) return;
        _tagVideoFileIndex = 0;
        PlayVideo(_tagVideoFileList[0], trackSiblings: false);
        TagVideoFileListPanel.SelectedIndex = 0;
        if (TagVideoFileListPanel.Items.Count > 0)
            TagVideoFileListPanel.ScrollIntoView(TagVideoFileListPanel.Items[0]);
    }

    /// <summary>今再生中の動画だけを一覧上で選択状態にする（複数選択とは独立した明示的な同期操作）。</summary>
    private void BtnSelectCurrentTagVideoFile_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath == null) return;
        var idx = _tagVideoFileList.IndexOf(_videoPath);
        if (idx < 0) return;
        TagVideoFileListPanel.SelectedIndex = idx;
        TagVideoFileListPanel.ScrollIntoView(TagVideoFileListPanel.Items[idx]);
    }

    private void BtnBulkEditTagVideoFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagVideoFileListPanel.SelectedItems.Cast<TagVideoFileListItem>().Select(i => i.Path).ToList();
        BulkEditTagsForFiles(paths, TagDomain.Video);
    }

    private void BtnBulkDeleteTagVideoFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagVideoFileListPanel.SelectedItems.Cast<TagVideoFileListItem>().Select(i => i.Path).ToList();
        BulkDeleteTagFiles(paths);
    }

    private void TagVideoFileListContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        UpdateTagClipboardMenuItems(MenuCopyTagVideoFileTags, MenuPasteTagVideoFileTags, TagVideoFileListPanel.SelectedItems.Count, TagDomain.Video);
        MenuOpenTagVideoFileInExplorer.IsEnabled = TagVideoFileListPanel.SelectedItems.Count == 1;
        MenuOpenTagVideoFileWithDefault.IsEnabled = TagVideoFileListPanel.SelectedItems.Count == 1;
        var paths = TagVideoFileListPanel.SelectedItems.Cast<TagVideoFileListItem>().Select(i => i.Path).ToList();
        BuildTagPresetPasteSubmenu(MenuPasteTagVideoPresetFiles, paths, TagDomain.Video);
        BuildMoveFilesSubmenu(MenuMoveTagVideoFiles, paths.Count,
            _tagVideoMoveFolders.Select(f => (f, f, false)),
            (folder, _) => BulkMoveTagFiles(paths, folder));
    }

    private void BtnOpenTagVideoFileWithDefault_Click(object sender, RoutedEventArgs e)
    {
        if (TagVideoFileListPanel.SelectedItems.Count != 1) return;
        OpenWithDefaultProgram(((TagVideoFileListItem)TagVideoFileListPanel.SelectedItems[0]!).Path);
    }

    private void BtnOpenTagVideoFileInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (TagVideoFileListPanel.SelectedItems.Count != 1) return;
        OpenFileLocationInExplorer(((TagVideoFileListItem)TagVideoFileListPanel.SelectedItems[0]!).Path);
    }

    private void BtnCopyTagVideoFileTags_Click(object sender, RoutedEventArgs e)
    {
        if (TagVideoFileListPanel.SelectedItems.Count != 1) return;
        CopyTagsFromFile(((TagVideoFileListItem)TagVideoFileListPanel.SelectedItems[0]!).Path, TagDomain.Video);
    }

    private void BtnPasteTagVideoFileTags_Click(object sender, RoutedEventArgs e)
    {
        var paths = TagVideoFileListPanel.SelectedItems.Cast<TagVideoFileListItem>().Select(i => i.Path).ToList();
        PasteTagsToFiles(paths, TagDomain.Video);
    }

    private void BtnToggleTagWrap_Click(object sender, RoutedEventArgs e)
    {
        _tagFileListWrapTags = !_tagFileListWrapTags;
        ApplyTagFileListWrapSetting();
        SaveStateOnly();
    }

    private void BtnToggleTagVideoWrap_Click(object sender, RoutedEventArgs e) => BtnToggleTagWrap_Click(sender, e);

    /// <summary>
    /// タグ閲覧/タグ動画のファイル一覧で、タグ表示を折り返す/折り返さないを両方のListBoxに反映する。
    /// 折り返さない場合はタグが1行に並ぶため、代わりに水平スクロールを有効にしてはみ出した分を見られるようにする。
    /// </summary>
    private void ApplyTagFileListWrapSetting()
    {
        var template = (DataTemplate)FindResource(_tagFileListWrapTags ? "TagListItemTemplateWrap" : "TagListItemTemplateNoWrap");
        TagFileListPanel.ItemTemplate = template;
        TagVideoFileListPanel.ItemTemplate = template;

        var hsv = _tagFileListWrapTags ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        ScrollViewer.SetHorizontalScrollBarVisibility(TagFileListPanel, hsv);
        ScrollViewer.SetHorizontalScrollBarVisibility(TagVideoFileListPanel, hsv);

        var label = _tagFileListWrapTags ? "↔ 折り返さない" : "↕ 折り返す";
        BtnToggleTagWrap.Content = label;
        BtnToggleTagVideoWrap.Content = label;
    }

    /// <summary>チェックが入っている（無効リストに無い）動画タグモードのソースフォルダを重複・親子関係を除去した上で返す。</summary>
    private List<string> GetActiveTagVideoFolders() =>
        DedupeNestedFolders(_tagVideoSourceFolders.Where(f => !_tagVideoDisabledFolders.Contains(f)));

    private async Task<List<TagFileEntry>> BuildTagVideoFileEntriesAsync(CancellationToken ct)
    {
        var folders = GetActiveTagVideoFolders();
        var sort = _folderSort;
        var sortDir = _folderSortDir;

        var entries = await Task.Run(async () =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            var list = new List<TagFileEntry>();
            int scanned = 0;
            int folderIdx = 0;
            string currentFolder = "";
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeatTask = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(10000, heartbeatCts.Token);
                        TagScanLog(
                            $"[TagVideoScan] 経過{stopwatch.Elapsed.TotalSeconds:F0}秒 現在: フォルダ{folderIdx}/{folders.Count} \"{currentFolder}\" {scanned:N0}件走査済み / {list.Count:N0}件該当");
                    }
                }
                catch (OperationCanceledException) { }
            }, heartbeatCts.Token);

            try
            {
                foreach (var folder in folders)
                {
                    folderIdx++;
                    currentFolder = folder;
                    ct.ThrowIfCancellationRequested();
                    TagScanLog($"[TagVideoScan] フォルダ{folderIdx}/{folders.Count}開始: {folder}");

                    if (!Directory.Exists(folder))
                    {
                        TagScanLog($"[TagVideoScan] フォルダが見つかりません（スキップ）: {folder}");
                        continue;
                    }

                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                    {
                        scanned++;
                        if (Theme.VideoExtensions.Contains(file.Extension.ToLowerInvariant()))
                            list.Add(new TagFileEntry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTime));

                        if (scanned % 1000 == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            var s = scanned; var m = list.Count; var fi = folderIdx; var fc = folders.Count;
                            Dispatcher.BeginInvoke(() =>
                                TxtTagVideoFileListHeader.Text = $"リスト作成中... {s:N0}件走査 / {m:N0}件該当（フォルダ{fi}/{fc}）");
                        }
                    }
                    TagScanLog($"[TagVideoScan] フォルダ{folderIdx}/{folders.Count}完了: {folder}（累計{scanned:N0}件走査 / {list.Count:N0}件該当）");
                }
            }
            finally
            {
                heartbeatCts.Cancel();
                try { await heartbeatTask; } catch { }
            }

            ct.ThrowIfCancellationRequested();

            Dispatcher.BeginInvoke(() => TxtTagVideoFileListHeader.Text = $"並べ替え中...（{list.Count:N0}件）");

            switch (sort)
            {
                case "name":
                    list = [.. list.OrderBy(e => Path.GetFileName(e.Path), NaturalStringComparer.Instance)];
                    if (sortDir == "desc") list.Reverse();
                    break;
                case "date":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Ticks)] : [.. list.OrderByDescending(e => e.Ticks)];
                    break;
                case "created":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Created)] : [.. list.OrderByDescending(e => e.Created)];
                    break;
                case "size":
                    list = sortDir == "asc" ? [.. list.OrderBy(e => e.Size)] : [.. list.OrderByDescending(e => e.Size)];
                    break;
                case "random":
                    var rnd = new Random();
                    list = [.. list.OrderBy(_ => rnd.Next())];
                    break;
            }
            return list;
        }, ct);

        return entries;
    }

    /// <summary>有効なソースフォルダ横断で、現在の検索条件に合う動画をランダムに1つ開く（ドライブをまたいでも可）。</summary>
    private async void OpenRandomFromActiveTagVideoFolders()
    {
        _tagVideoListCts?.Cancel();
        _tagVideoListCts = new CancellationTokenSource();
        var ct = _tagVideoListCts.Token;

        TxtTagVideoFileListHeader.Text = "リスト作成中...";
        SetStatus("ソースフォルダを走査しています...");

        List<string> results;
        try
        {
            results = await ComputeTagVideoSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); return; }
        if (ct.IsCancellationRequested) return;

        _tagVideoFileList = results;
        if (_tagVideoFileList.Count == 0)
        {
            SetStatus("対象ファイルが見つかりません（有効なソースフォルダ・検索条件を確認してください）");
            TxtTagVideoFileListHeader.Text = "ファイル一覧";
            RebuildTagVideoFileListPanel();
            return;
        }

        var pickedIdx = new Random().Next(_tagVideoFileList.Count);
        var picked = _tagVideoFileList[pickedIdx];
        _tagVideoFileList.RemoveAt(pickedIdx);
        _tagVideoFileList.Insert(0, picked);
        _tagVideoFileIndex = 0;

        PlayVideo(picked, trackSiblings: false);
    }

    /// <summary>現在開いているファイルの識別キー（パス＋サイズ＋更新日時）を返す。tagvideoモードでは再生中の動画を対象にする。</summary>
    private string? CurrentTagFilePath => _mode == "tagvideo" ? _videoPath : _archivePath;

    /// <summary>タグの読み書き先（画像用/動画用のテーブル一式）をモードに応じて切り替える。</summary>
    private TagDomain CurrentTagDomain => _mode == "tagvideo" ? TagDomain.Video : TagDomain.Image;

    private (string Path, long Size, long Ticks)? GetCurrentFileIdentity()
        => CurrentTagFilePath == null ? null : GetFileIdentity(CurrentTagFilePath);

    /// <summary>指定ファイルの識別キー（パス＋サイズ＋更新日時）を返す。</summary>
    private static (string Path, long Size, long Ticks)? GetFileIdentity(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return (path, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch { return null; }
    }

    private List<Tag> GetCurrentFileTags()
    {
        var identity = GetCurrentFileIdentity();
        if (identity == null) return [];
        var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, CurrentTagDomain);
        return entry == null ? [] : TagRepository.GetTagsForFile(entry.Id, CurrentTagDomain);
    }

    private string? GetCurrentWorkTitle()
    {
        var identity = GetCurrentFileIdentity();
        if (identity == null) return null;
        var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, CurrentTagDomain);
        return entry?.WorkTitle;
    }

    /// <summary>作品名テキストボックスの内容をフォーカスアウト/Enterで保存する。未変更なら何もしない。</summary>
    private void SaveWorkTitleFromText(string text)
    {
        var identity = GetCurrentFileIdentity();
        if (identity == null) return;

        var title = text.Trim();
        if (title == (GetCurrentWorkTitle() ?? "")) return;

        var entryId = TagRepository.GetOrCreateFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, CurrentTagDomain);
        TagRepository.SetWorkTitle(entryId, string.IsNullOrEmpty(title) ? null : title, CurrentTagDomain);
    }

    /// <summary>
    /// タグモード専用の削除。設定済みの削除フォルダへ移動する他モードとは異なり、
    /// ソースフォルダがドライブをまたいでも迷わないようWindowsのゴミ箱へ送る。
    /// </summary>
    private async void DeleteCurrentFileToRecycleBin()
    {
        if (_archivePath == null) return;
        var identity = GetCurrentFileIdentity();
        var path = _archivePath;

        if (new Dialogs.ConfirmDialog($"「{Path.GetFileName(path)}」をゴミ箱へ移動しますか？") { Owner = this }.ShowDialog() != true)
            return;

        try
        {
            await ReleaseArchiveLoadAsync(); // 展開中のアーカイブを開いたままだと削除に失敗するため
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

            if (identity != null)
                TagRepository.DeleteFileEntryByIdentity(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, CurrentTagDomain);

            SetStatus($"ゴミ箱へ移動しました: {Path.GetFileName(path)}");
            AfterTagFileRemovedFromList();
        }
        catch (Exception ex)
        {
            ShowError($"ゴミ箱への移動に失敗しました:\n{ex.Message}");
        }
    }

    /// <summary>
    /// タグモードで削除/移動によりディスク上から居なくなったファイルを_tagFileListから除去し、次のファイルへ進む。
    /// 閲覧/抽出モードのAfterFileAction()は_folderArchives（単一フォルダ前提）を更新するだけで、
    /// タグモード独自の_tagFileList（検索結果・複数フォルダ横断のランダム一覧）には反映されないため分離。
    /// </summary>
    private void AfterTagFileRemovedFromList()
    {
        int oldIdx = _tagFileIndex;
        if (oldIdx >= 0 && oldIdx < _tagFileList.Count)
        {
            // 参照を変えずに書き換えると、右サイドバーの再描画判定（参照比較）に引っかからず表示が更新されない
            _tagFileList = [.. _tagFileList.Where((_, i) => i != oldIdx)];
        }

        if (_tagFileList.Count == 0 || !_openNextAfterRemove)
        {
            if (_viewerOpen) CloseViewer();
            _archivePath = null;
            LoadCancelledPanel.Visibility = Visibility.Collapsed;
            _tagFileIndex = -1;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            EmptyMessage.Visibility = Visibility.Visible;
            UpdateNavigation();
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        int idx = Math.Clamp(oldIdx, 0, _tagFileList.Count - 1);
        _tagFileIndex = idx;
        CloseViewer();
        LoadArchive(_tagFileList[idx], keepViewer: false);
    }

    /// <summary>動画タグモード専用の削除。画像タグモードのDeleteCurrentFileToRecycleBinと同じ考え方で、Windowsのゴミ箱へ送る。</summary>
    private void DeleteCurrentTagVideoToRecycleBin()
    {
        if (_videoPath == null) return;
        var identity = GetCurrentFileIdentity();
        var path = _videoPath;

        if (new Dialogs.ConfirmDialog($"「{Path.GetFileName(path)}」をゴミ箱へ移動しますか？") { Owner = this }.ShowDialog() != true)
            return;

        try
        {
            StopVideo();
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

            if (identity != null)
                TagRepository.DeleteFileEntryByIdentity(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, TagDomain.Video);

            SetStatus($"ゴミ箱へ移動しました: {Path.GetFileName(path)}");
            AfterTagVideoFileRemovedFromList();
        }
        catch (Exception ex)
        {
            ShowError($"ゴミ箱への移動に失敗しました:\n{ex.Message}");
        }
    }

    /// <summary>動画タグモードで削除/移動によりディスク上から居なくなったファイルを_tagVideoFileListから除去し、次のファイルへ進む。</summary>
    private void AfterTagVideoFileRemovedFromList()
    {
        int oldIdx = _tagVideoFileIndex;
        if (oldIdx >= 0 && oldIdx < _tagVideoFileList.Count)
        {
            _tagVideoFileList = [.. _tagVideoFileList.Where((_, i) => i != oldIdx)];
        }

        if (_tagVideoFileList.Count == 0 || !_openNextAfterRemove)
        {
            _videoPath = null;
            _tagVideoFileIndex = -1;
            VideoOverlay.Visibility = Visibility.Collapsed;
            EmptyMessage.Visibility = Visibility.Visible;
            UpdateNavigation();
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        int idx = Math.Clamp(oldIdx, 0, _tagVideoFileList.Count - 1);
        _tagVideoFileIndex = idx;
        PlayVideo(_tagVideoFileList[idx], trackSiblings: false);
    }

    /// <summary>
    /// 左ペインの設定済みタグ1つぶんのピル。通常はクリックでそのタグだけで検索、
    /// removeMode（タグを外すモード）中は赤枠＋「×」付きで、クリックで表示中ファイルからそのタグを外す。
    /// </summary>
    private StackPanel BuildTagChipRow(Tag tag, bool removeMode = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 4, 4) };

        var bgColor = string.IsNullOrEmpty(tag.Color)
            ? Theme.PanelColor
            : (Color)ColorConverter.ConvertFromString(tag.Color)!;
        var bgBrush = new SolidColorBrush(bgColor);
        var fgBrush = ContrastForeground(bgBrush);

        var pill = new Border
        {
            Background = bgBrush,
            BorderBrush = removeMode ? new SolidColorBrush(Color.FromRgb(0xef, 0x44, 0x44)) : Theme.TagChipOutlineBrush(bgColor),
            BorderThickness = new Thickness(removeMode ? 2 : 1),
            CornerRadius = new CornerRadius(8),
            // タッチモードでは「タグを外す」ときに指で押せる大きさにする
            Padding = _touchMode ? new Thickness(9, 5, 9, 5) : new Thickness(7, 1, 7, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = removeMode ? "クリックでこのファイルからタグを外す" : _touchMode ? null : "クリックでこのタグだけで検索",
            Child = new TextBlock
            {
                Text = removeMode ? $"{tag.Name} ×" : tag.Name,
                Foreground = fgBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 11
            }
        };
        if (removeMode)
            pill.MouseLeftButtonUp += (_, _) => ToggleCurrentFileTag(tag.Id, add: false);
        else if (!_touchMode)
            // タッチモードでは検索に使わない（指が触れただけで、送って見ている一覧が置き換わってしまうため）
            pill.MouseLeftButtonUp += (_, _) => SearchByTagOnly(tag.Id);
        row.Children.Add(pill);
        return row;
    }

    /// <summary>左ペインの設定済みタグをクリックしたとき、そのタグ1つだけの検索条件に置き換えて検索を実行する。</summary>
    private void SearchByTagOnly(long tagId)
    {
        if (_mode == "tagvideo")
        {
            _tagVideoSearchTagIds = [tagId];
            RebuildTagVideoSearchChips();
            SaveStateOnly();
            ExecuteTagVideoSearch();
        }
        else
        {
            _tagSearchTagIds = [tagId];
            RebuildTagSearchChips();
            SaveStateOnly();
            ExecuteTagSearch();
        }
    }

    /// <summary>ダイアログを開かずに左ペイン上でタグの付け外しができるよう、全タグをカテゴリ別チェックボックスで並べる。
    /// カテゴリ内は2列（Z字：左→右、上→下）で詰めて表示する。</summary>
    private void BuildInlineTagCheckboxArea()
    {
        _tagCategoryScrollers.Clear();

        var currentIds = GetCurrentFileTags().Select(t => t.Id).ToHashSet();
        var usageCounts = TagRepository.GetTagUsageCounts(CurrentTagDomain);

        var checklistHeaderRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        checklistHeaderRow.Children.Add(new TextBlock
        {
            Text = "タグ一覧（チェックで付け外し）",
            Foreground = Theme.TextBrush,
            FontFamily = new FontFamily(Theme.FontFamily),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var sortLabel = _tagChecklistSort switch
        {
            "usage" => "並び: 件数順",
            "name" => "並び: 名前順",
            _ => "並び: 通常順"
        };
        var sortToggleBtn = CreateSidebarButton(sortLabel, () =>
        {
            // 通常順 → 件数順 → 名前順 → 通常順 … の順に切り替える
            _tagChecklistSort = _tagChecklistSort switch
            {
                "default" => "usage",
                "usage" => "name",
                _ => "default"
            };
            SaveStateOnly();
            RebuildSidebar();
        });
        sortToggleBtn.ToolTip = "クリックで 通常順 → 件数順 → 名前順 を切り替え";
        sortToggleBtn.Padding = _touchMode ? new Thickness(8, 4, 8, 4) : new Thickness(6, 0, 6, 0);
        sortToggleBtn.Margin = new Thickness(8, 0, 0, 0);
        checklistHeaderRow.Children.Add(sortToggleBtn);
        LeftSidebar.Children.Add(checklistHeaderRow);

        System.Windows.Controls.CheckBox BuildCheckbox(Tag tag)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var swatch = new Border
            {
                Width = 12,
                Height = 12,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 6, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = Theme.BorderBrush,
                Background = string.IsNullOrEmpty(tag.Color)
                    ? Brushes.Transparent
                    : new SolidColorBrush((Color)ColorConverter.ConvertFromString(tag.Color)!)
            };
            panel.Children.Add(swatch);
            panel.Children.Add(new TextBlock { Text = tag.Name, Foreground = Theme.TextBrush, FontFamily = new FontFamily(Theme.FontFamily), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(new TextBlock
            {
                Text = $" ({usageCounts.GetValueOrDefault(tag.Id)})",
                Foreground = Theme.SubtextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 11
            });

            var checkBox = new System.Windows.Controls.CheckBox
            {
                Content = panel,
                Foreground = Theme.TextBrush,
                Margin = new Thickness(0, 2, 4, 2),
                IsChecked = currentIds.Contains(tag.Id)
            };
            if (_touchMode)
            {
                // 行の上下に余白を足して、指で押せる高さにする（余白も含めて行全体が押せる）
                checkBox.Padding = new Thickness(4, 6, 0, 6);
                checkBox.VerticalContentAlignment = VerticalAlignment.Center;
            }
            checkBox.Checked += (_, _) => ToggleCurrentFileTag(tag.Id, true);
            checkBox.Unchecked += (_, _) => ToggleCurrentFileTag(tag.Id, false);
            checkBox.ToolTip = "右クリックで名前変更";
            checkBox.MouseRightButtonUp += (_, e) => { RenameTagFromChecklist(tag); e.Handled = true; };
            return checkBox;
        }

        void AddTagGrid(IReadOnlyList<Tag> tags, double indent)
        {
            if (tags.Count == 0) return;
            var ordered = _tagChecklistSort switch
            {
                "usage" => tags.OrderByDescending(t => usageCounts.GetValueOrDefault(t.Id)).ThenBy(t => t.SortOrder).ThenBy(t => t.Name),
                "name" => tags.OrderBy(t => t.Name, NaturalStringComparer.Instance).ThenBy(t => t.SortOrder),
                _ => tags.AsEnumerable()
            };
            var grid = new UniformGrid { Columns = 2 };
            foreach (var tag in ordered)
                grid.Children.Add(BuildCheckbox(tag));

            if (_touchMode)
            {
                // タッチモードではカテゴリ内スクロールにしない。スクロールの入れ子は指では扱いにくいので、
                // パネル全体の1本のスクロールだけにする
                grid.Margin = new Thickness(indent, 0, 0, 0);
                LeftSidebar.Children.Add(grid);
                return;
            }

            // タグ数が多いカテゴリは、左ペイン全体を占領しないようカテゴリ内だけ縦スクロールにする。
            // 常にScrollViewer(MaxHeight指定)でラップし、実際の描画高さがしきい値を超えた場合のみ
            // Autoでスクロールバーが自動的に出る方式にする（行数×見積もり行高の事前計算だと実際の描画サイズと
            // ずれてスクロールが出ない/出すぎるため、WPFのレイアウトに実測させたほうが確実）。
            const int maxRowsBeforeScroll = 20;
            const double rowHeight = 26;
            var scroller = new ScrollViewer
            {
                MaxHeight = maxRowsBeforeScroll * rowHeight,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(indent, 0, 0, 0),
                Content = grid
            };
            // このScrollViewer自身のネイティブなホイール処理には頼らない（動的に作り直す要素では不安定なため）。
            // ホイールの実際の駆動はWindow_PreviewMouseWheelが_tagCategoryScrollers経由で一元的に行う。
            _tagCategoryScrollers.Add(scroller);
            LeftSidebar.Children.Add(scroller);
        }

        foreach (var major in TagRepository.GetMajorCategories(CurrentTagDomain))
        {
            var minors = TagRepository.GetMinorCategories(major.Id, CurrentTagDomain);
            if (minors.Count == 0) continue;

            LeftSidebar.Children.Add(new TextBlock
            {
                Text = major.Name,
                Foreground = Theme.TextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 6, 0, 2)
            });

            foreach (var minor in minors)
            {
                var minorHeaderRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 2, 0, 1) };
                minorHeaderRow.Children.Add(new TextBlock
                {
                    Text = minor.Name,
                    Foreground = Theme.SubtextBrush,
                    FontFamily = new FontFamily(Theme.FontFamily),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var addTagToMinorBtn = CreateSidebarButton("+", () => QuickAddTagToMinorCategory(minor));
                addTagToMinorBtn.Padding = new Thickness(6, 0, 6, 0);
                addTagToMinorBtn.Margin = new Thickness(4, 0, 0, 0);
                addTagToMinorBtn.ToolTip = $"「{minor.Name}」にタグを追加";
                // タグの新規追加は名前の入力が要るので、タッチモードでは出さない
                if (!_touchMode) minorHeaderRow.Children.Add(addTagToMinorBtn);
                LeftSidebar.Children.Add(minorHeaderRow);

                AddTagGrid(TagRepository.GetTagsByMinorCategory(minor.Id, CurrentTagDomain), 16);
            }
        }

        var uncategorized = TagRepository.GetAllTags(CurrentTagDomain).Where(t => t.MinorCategoryId == null).ToList();
        if (uncategorized.Count > 0)
        {
            LeftSidebar.Children.Add(new TextBlock
            {
                Text = "未分類",
                Foreground = Theme.TextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 6, 0, 2)
            });
            AddTagGrid(uncategorized, 8);
        }
    }

    /// <summary>1行の入力ダイアログで中カテゴリ配下にタグを即時追加する（タグ管理ダイアログを開かずに済ませる）。</summary>
    private void QuickAddTagToMinorCategory(MinorCategory minor)
    {
        var dlg = new Dialogs.InputDialog("タグ追加", $"「{minor.Name}」に追加するタグ名:") { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.InputText)) return;
        var name = dlg.InputText.Trim();

        var domain = CurrentTagDomain;
        var existingTag = TagRepository.GetAllTags(domain).FirstOrDefault(t => t.Name == name);
        if (existingTag != null)
        {
            var existingCategoryName = existingTag.MinorCategoryId is long minorId
                ? TagRepository.GetMinorCategoryById(minorId, domain)?.Name ?? "不明なカテゴリ"
                : "未分類";
            new Dialogs.ConfirmDialog(
                $"「{name}」は既に「{existingCategoryName}」カテゴリにあります。\nそちらのタグを設定します。",
                "タグ追加", okOnly: true) { Owner = this }.ShowDialog();

            ToggleCurrentFileTag(existingTag.Id, true);
            return;
        }

        var existing = TagRepository.GetTagsByMinorCategory(minor.Id, domain);
        var sortOrder = existing.Count == 0 ? 0 : existing.Max(t => t.SortOrder) + 1;
        var id = TagRepository.AddTag(name, minor.Id, sortOrder, domain);
        if (!string.IsNullOrEmpty(minor.Color))
            TagRepository.SetTagColor(id, minor.Color, domain);

        // 左ペインから追加したタグは、今開いているファイルにそのまま付与する
        ToggleCurrentFileTag(id, true);
    }

    /// <summary>左ペインのタグ一覧を右クリックしたとき、そのタグの名前変更ダイアログを開く。</summary>
    private void RenameTagFromChecklist(Tag tag)
    {
        var domain = CurrentTagDomain;
        var dlg = new Dialogs.InputDialog("タグ名変更", "新しい名前:", tag.Name) { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.InputText)) return;
        var name = dlg.InputText.Trim();
        if (name == tag.Name) return;

        if (TagRepository.GetAllTags(domain).Any(t => t.Name == name))
        {
            new Dialogs.ConfirmDialog($"「{name}」は既に存在します。", "タグ名変更", okOnly: true) { Owner = this }.ShowDialog();
            return;
        }

        TagRepository.RenameTag(tag.Id, name, domain);
        RebuildSidebar();
    }

    private void ToggleCurrentFileTag(long tagId, bool add)
    {
        var identity = GetCurrentFileIdentity();
        if (identity == null) return;
        var entryId = TagRepository.GetOrCreateFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, CurrentTagDomain);
        if (add) TagRepository.AddFileTag(entryId, tagId, CurrentTagDomain);
        else TagRepository.RemoveFileTag(entryId, tagId, CurrentTagDomain);
        RebuildSidebar();
        RefreshCurrentTagFileListDisplay();
    }

    private void OpenTagPickerForCurrentFile()
    {
        var identity = GetCurrentFileIdentity();
        if (identity == null) return;
        var domain = CurrentTagDomain;
        var entryId = TagRepository.GetOrCreateFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);
        var current = TagRepository.GetTagsForFile(entryId, domain).Select(t => t.Id).ToHashSet();

        var dlg = new Dialogs.TagPickerDialog(current, initialWidth: _tagPickerDialogWidth, initialHeight: _tagPickerDialogHeight, domain: domain) { Owner = this };
        var result = dlg.ShowDialog();
        _tagPickerDialogWidth = dlg.Width;
        _tagPickerDialogHeight = dlg.Height;
        SaveStateOnly();
        if (result != true) return;

        foreach (var id in dlg.SelectedTagIds.Except(current))
            TagRepository.AddFileTag(entryId, id, domain);
        foreach (var id in current.Except(dlg.SelectedTagIds))
            TagRepository.RemoveFileTag(entryId, id, domain);

        RebuildSidebar();
        RefreshCurrentTagFileListDisplay();
    }

    /// <summary>
    /// ファイル一覧で複数選択した状態から一括でタグを変更する。全選択ファイルに共通するタグだけを
    /// 初期チェック状態にして表示し、そこから追加でチェックしたタグは全ファイルへ追加、外したタグは
    /// 全ファイルから除去する。もともと一部のファイルにしか付いていない（共通ではない）タグには触れない。
    /// </summary>
    private void BulkEditTagsForFiles(List<string> paths, TagDomain domain)
    {
        if (paths.Count == 0) return;

        var identities = new List<(string Path, long Size, long Ticks)>();
        var perFileTagIds = new List<HashSet<long>>();
        foreach (var path in paths)
        {
            var identity = GetFileIdentity(path);
            if (identity == null) continue;
            identities.Add(identity.Value);
            var entry = TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);
            perFileTagIds.Add(entry == null ? [] : [.. TagRepository.GetTagsForFile(entry.Id, domain).Select(t => t.Id)]);
        }
        if (identities.Count == 0) return;

        var common = perFileTagIds.Aggregate((a, b) => { a.IntersectWith(b); return a; });

        var dlg = new Dialogs.TagPickerDialog(common, enforceRequiredCategories: false,
            _tagPickerDialogWidth, _tagPickerDialogHeight, domain: domain) { Owner = this };
        var result = dlg.ShowDialog();
        _tagPickerDialogWidth = dlg.Width;
        _tagPickerDialogHeight = dlg.Height;
        SaveStateOnly();
        if (result != true) return;

        var toAdd = dlg.SelectedTagIds.Except(common).ToList();
        var toRemove = common.Except(dlg.SelectedTagIds).ToList();
        if (toAdd.Count == 0 && toRemove.Count == 0) return;

        foreach (var identity in identities)
        {
            var entryId = TagRepository.GetOrCreateFileEntry(identity.Path, identity.Size, identity.Ticks, domain);
            foreach (var id in toAdd) TagRepository.AddFileTag(entryId, id, domain);
            foreach (var id in toRemove) TagRepository.RemoveFileTag(entryId, id, domain);
        }

        SetStatus($"{identities.Count}件のファイルにタグを適用しました");
        RebuildSidebar();
        RefreshCurrentTagFileListDisplay();
    }

    // ======== タグのコピー＆貼り付け（ファイル一覧の右クリックメニュー） ========

    /// <summary>
    /// 「タグをコピー」で控えたタグ。画像用と動画用でタグIDは別テーブルなので、どちらのドメインでコピーしたかも持ち、
    /// 同じドメインのファイル一覧でしか貼り付けできないようにする。名前とコピー元はメニューのツールチップ表示用。
    /// </summary>
    private HashSet<long>? _copiedTagIds;
    private TagDomain _copiedTagDomain;
    private List<string> _copiedTagNames = [];
    private string _copiedTagSourceName = "";

    /// <summary>
    /// コピーは「1件だけ選択しているとき」のみ、貼り付けは「同じドメインでコピー済み、かつ1件以上選択しているとき」のみ有効にする。
    /// </summary>
    private void UpdateTagClipboardMenuItems(MenuItem copyItem, MenuItem pasteItem, int selectedCount, TagDomain domain)
    {
        copyItem.IsEnabled = selectedCount == 1;

        var canPaste = _copiedTagIds is { Count: > 0 } && _copiedTagDomain == domain && selectedCount > 0;
        pasteItem.IsEnabled = canPaste;
        pasteItem.Header = canPaste ? $"タグを貼り付け（{_copiedTagIds!.Count}個）" : "タグを貼り付け";
        pasteItem.ToolTip = canPaste ? $"コピー元: {_copiedTagSourceName}\n{string.Join(", ", _copiedTagNames)}" : null;
    }

    /// <summary>指定ファイルに設定されているタグを控える。タグが1つも無ければ、前回コピーした内容は上書きしない。</summary>
    private void CopyTagsFromFile(string path, TagDomain domain)
    {
        var identity = GetFileIdentity(path);
        var entry = identity == null ? null
            : TagRepository.FindFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);
        List<Tag> tags = entry == null ? [] : TagRepository.GetTagsForFile(entry.Id, domain);
        var fileName = Path.GetFileName(path);
        if (tags.Count == 0)
        {
            SetStatus($"「{fileName}」にはタグが設定されていません");
            return;
        }

        _copiedTagIds = [.. tags.Select(t => t.Id)];
        _copiedTagDomain = domain;
        _copiedTagNames = [.. tags.Select(t => t.Name)];
        _copiedTagSourceName = fileName;
        SetStatus($"「{fileName}」のタグ{tags.Count}個をコピーしました: {string.Join(", ", _copiedTagNames)}");
    }

    /// <summary>
    /// 控えておいたタグを選択中の全ファイルへ追加する（貼り付け）。既に付いているタグはそのまま、
    /// 各ファイルに元から付いている別のタグも消さない「追加のみ」の操作。
    /// </summary>
    private void PasteTagsToFiles(List<string> paths, TagDomain domain)
    {
        if (paths.Count == 0 || _copiedTagIds is not { Count: > 0 } || _copiedTagDomain != domain) return;

        // コピーした後にタグ管理で削除されたタグは付けようがないので除外する
        var existingIds = TagRepository.GetAllTags(domain).Select(t => t.Id).ToHashSet();
        var tagIds = _copiedTagIds.Where(existingIds.Contains).ToList();
        if (tagIds.Count == 0)
        {
            _copiedTagIds = null;
            SetStatus("コピーしたタグは既に削除されています");
            return;
        }

        AddTagsToFiles(paths, tagIds, domain, "");
    }

    /// <summary>
    /// 指定タグを全ファイルへ追加する（コピーの貼り付け・プリセットの貼り付け共通）。元から付いているタグは消さない。
    /// sourceLabel: ステータス表示用（「プリセット「○○」の」など）。
    /// </summary>
    private void AddTagsToFiles(List<string> paths, List<long> tagIds, TagDomain domain, string sourceLabel)
    {
        int applied = 0;
        foreach (var path in paths)
        {
            var identity = GetFileIdentity(path);
            if (identity == null) continue;
            var entryId = TagRepository.GetOrCreateFileEntry(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);
            foreach (var id in tagIds) TagRepository.AddFileTag(entryId, id, domain);
            applied++;
        }
        if (applied == 0) return;

        SetStatus($"{applied}件のファイルに{sourceLabel}タグ{tagIds.Count}個を貼り付けました");
        RebuildSidebar();
        RefreshCurrentTagFileListDisplay();
    }

    // ======== タグプリセット（名前付きのタグの組み合わせ） ========

    /// <summary>左ペインのボタンから、表示中ファイルに今付いているタグの組み合わせに名前を付けてプリセット登録する。</summary>
    private void SaveCurrentTagsAsPreset()
    {
        var tags = GetCurrentFileTags();
        if (tags.Count == 0)
        {
            SetStatus("タグが設定されていないため、プリセット登録できません");
            return;
        }

        var domain = CurrentTagDomain;
        var dlg = new Dialogs.InputDialog("タグプリセット登録", $"プリセット名を入力してください（タグ{tags.Count}個）") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var name = dlg.InputText.Trim();
        if (name.Length == 0) return;

        if (TagRepository.GetTagPresets(domain).Any(p => p.Name == name)
            && new Dialogs.ConfirmDialog($"プリセット「{name}」は既にあります。今のタグの組み合わせで上書きしますか？") { Owner = this }.ShowDialog() != true)
            return;

        TagRepository.SaveTagPreset(name, tags.Select(t => t.Id), domain);
        SetStatus($"プリセット「{name}」を登録しました: {string.Join(", ", tags.Select(t => t.Name))}");
        RebuildSidebar(); // 左ペインの「プリセットで設定」に登録したプリセットを出す
    }

    /// <summary>
    /// 左ペインの開閉式「プリセットで設定」（タグ閲覧/タグ動画共通）。開いている間はプリセットごとのボタンを並べ、
    /// ワンクリックで表示中ファイルにそのプリセットのタグを追加する（右クリックの貼り付けと同じく追加のみ、既存タグは消さない）。
    /// プリセットのタグが既に全部付いているボタンには✓を付ける。
    /// </summary>
    private void BuildTagPresetQuickPane()
    {
        // ファイルを開いていない間も、プリセット管理に入れるようペイン自体は出す（プリセットのボタンは押せない）
        var path = CurrentTagFilePath;
        var domain = CurrentTagDomain;
        var presets = TagRepository.GetTagPresets(domain);

        var headerRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var manageBtn = CreateSidebarButton("📋 管理", () => OpenTagPresetManagerDialog());
        manageBtn.Margin = new Thickness(4, 0, 0, 0);
        manageBtn.Padding = new Thickness(6, 3, 6, 3);
        manageBtn.ToolTip = "タグプリセット管理（名前変更・タグの編集・削除・並べ替え）";
        DockPanel.SetDock(manageBtn, Dock.Right);
        // プリセット管理はダイアログでの編集・入力になるので、タッチモードでは出さない
        if (!_touchMode) headerRow.Children.Add(manageBtn);

        var headerBtn = CreateSidebarButton($"{(_tagPresetPaneOpen ? "▼" : "▶")} プリセットで設定（{presets.Count}）", () =>
        {
            _tagPresetPaneOpen = !_tagPresetPaneOpen;
            SaveStateOnly();
            RebuildSidebar();
        });
        headerBtn.Margin = new Thickness(0);
        headerBtn.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
        headerBtn.ToolTip = "クリックで開閉。プリセットを押すと、このファイルにそのタグをまとめて追加します";
        headerRow.Children.Add(headerBtn);
        LeftSidebar.Children.Add(headerRow);

        if (!_tagPresetPaneOpen) return;

        if (presets.Count == 0)
        {
            AddSidebarText("（プリセットが登録されていません）", fontSize: 12);
            return;
        }

        var currentIds = path == null ? [] : GetCurrentFileTags().Select(t => t.Id).ToHashSet();
        foreach (var preset in presets)
        {
            var tagIds = preset.Tags.Select(t => t.Id).ToList();
            var alreadySet = tagIds.Count > 0 && tagIds.All(currentIds.Contains);
            var label = $"プリセット「{preset.Name}」の";

            // ボタンの中身: 1行目にプリセット名、2行目以降に設定されるタグを色付きピルで並べる
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = alreadySet ? $"✓ {preset.Name}" : preset.Name,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (tagIds.Count > 0)
            {
                var pills = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
                foreach (var tag in preset.Tags)
                    pills.Children.Add(BuildPresetTagPill(tag));
                content.Children.Add(pills);
            }
            else
            {
                content.Children.Add(new TextBlock
                {
                    Text = "（タグがすべて削除されています）",
                    Foreground = Theme.SubtextBrush,
                    FontFamily = new FontFamily(Theme.FontFamily),
                    FontSize = 11
                });
            }

            var btn = CreateSidebarButton("", () =>
            {
                if (path != null) AddTagsToFiles([path], tagIds, domain, label);
            });
            btn.Content = content;
            btn.Margin = new Thickness(0, 3, 0, 0);
            btn.Padding = new Thickness(6, 3, 6, 1);
            btn.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
            if (path == null || tagIds.Count == 0) DisableSidebarButton(btn);
            btn.ToolTip = path == null ? "ファイルを開くと設定できます"
                : alreadySet ? "このプリセットのタグは設定済みです"
                : "クリックでこのファイルにタグを追加";
            LeftSidebar.Children.Add(btn);
        }
    }

    /// <summary>プリセットのボタン内に並べる、タグ名＋タグ色の表示専用ピル（クリックはボタン側が受ける）。</summary>
    private static Border BuildPresetTagPill(Tag tag)
    {
        var bgColor = string.IsNullOrEmpty(tag.Color)
            ? Theme.PanelColor
            : (Color)ColorConverter.ConvertFromString(tag.Color)!;
        var bgBrush = new SolidColorBrush(bgColor);
        return new Border
        {
            Background = bgBrush,
            BorderBrush = Theme.TagChipOutlineBrush(bgColor),
            BorderThickness = new Thickness(1),
            // 右サイドバーのファイル一覧のタグ（TagListItemTemplateWrap）と同じ大きさに揃える
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 0, 3, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = tag.Name,
                Foreground = ContrastForeground(bgBrush),
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 9
            }
        };
    }

    /// <summary>
    /// 右クリックメニューの「プリセットから貼り付け」サブメニューを、開くたびにDBのプリセット一覧から作り直す。
    /// 末尾に「プリセット管理...」も置く。ヘッダーはTextBlockで渡す（「_」がアクセスキー扱いされるのを防ぐため）。
    /// </summary>
    private void BuildTagPresetPasteSubmenu(MenuItem menu, List<string> paths, TagDomain domain)
    {
        menu.Items.Clear();
        var presets = TagRepository.GetTagPresets(domain);
        if (presets.Count == 0)
            menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "（プリセットが登録されていません）" }, IsEnabled = false });

        foreach (var preset in presets)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = $"{preset.Name}（{preset.Tags.Count}個）" },
                ToolTip = preset.Tags.Count > 0 ? string.Join(", ", preset.Tags.Select(t => t.Name)) : "（タグがすべて削除されています）",
                IsEnabled = paths.Count > 0 && preset.Tags.Count > 0
            };
            var tagIds = preset.Tags.Select(t => t.Id).ToList();
            var label = $"プリセット「{preset.Name}」の";
            item.Click += (_, _) => AddTagsToFiles(paths, tagIds, domain, label);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var manageItem = new MenuItem { Header = "プリセット管理..." };
        manageItem.Click += (_, _) => OpenTagPresetManagerDialog();
        menu.Items.Add(manageItem);
    }

    /// <summary>ファイル一覧で複数選択したファイルをまとめてゴミ箱へ移動する（タグ閲覧/タグ動画共通、モードで分岐）。</summary>
    private async void BulkDeleteTagFiles(List<string> paths)
    {
        if (paths.Count == 0) return;
        long totalSize = 0;
        foreach (var path in paths)
        {
            try { totalSize += new FileInfo(path).Length; }
            catch { /* 存在しない・アクセス不可のファイルは合計に含めない */ }
        }
        if (new Dialogs.ConfirmDialog($"選択した{paths.Count}件をゴミ箱へ移動しますか？\n合計サイズ: {FormatSize(totalSize)}") { Owner = this }.ShowDialog() != true)
            return;

        // 展開中のアーカイブを開いたままだと削除に失敗するため
        if (_mode != "tagvideo" && _archivePath != null && paths.Contains(_archivePath))
            await ReleaseArchiveLoadAsync();

        var domain = CurrentTagDomain;
        var deletedPaths = new HashSet<string>();
        foreach (var path in paths)
        {
            var identity = GetFileIdentity(path);
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                if (identity != null)
                    TagRepository.DeleteFileEntryByIdentity(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);
                deletedPaths.Add(path);
            }
            catch { /* このファイルはスキップして続行 */ }
        }
        if (deletedPaths.Count == 0) return;

        SetStatus($"{deletedPaths.Count}件をゴミ箱へ移動しました");
        AfterTagFilesRemovedFromList(deletedPaths);
    }

    /// <summary>
    /// 一括削除/一括移動でディスク上から居なくなった複数ファイルを_tagFileList/_tagVideoFileListから除去する。
    /// 開いていたファイルが含まれていれば先頭のファイルを開き直す（タグ閲覧/タグ動画共通、モードで分岐）。
    /// </summary>
    private void AfterTagFilesRemovedFromList(HashSet<string> removedPaths)
    {
        if (_mode == "tagvideo")
        {
            _tagVideoFileList = [.. _tagVideoFileList.Where(p => !removedPaths.Contains(p))];
            if (_videoPath != null && removedPaths.Contains(_videoPath))
            {
                if (_tagVideoFileList.Count > 0 && _openNextAfterRemove)
                {
                    _tagVideoFileIndex = 0;
                    PlayVideo(_tagVideoFileList[0], trackSiblings: false);
                }
                else
                {
                    StopVideo();
                    _videoPath = null;
                    _tagVideoFileIndex = -1;
                    VideoOverlay.Visibility = Visibility.Collapsed;
                    EmptyMessage.Visibility = Visibility.Visible;
                    UpdateNavigation();
                    ClearStatusBar();
                    RebuildSidebar();
                }
            }
            else
            {
                _tagVideoFileIndex = _videoPath != null ? _tagVideoFileList.IndexOf(_videoPath) : -1;
                RebuildSidebar();
            }
        }
        else
        {
            _tagFileList = [.. _tagFileList.Where(p => !removedPaths.Contains(p))];
            if (_archivePath != null && removedPaths.Contains(_archivePath))
            {
                if (_tagFileList.Count > 0 && _openNextAfterRemove)
                {
                    _tagFileIndex = 0;
                    CloseViewer();
                    LoadArchive(_tagFileList[0]);
                }
                else
                {
                    if (_viewerOpen) CloseViewer();
                    _archivePath = null;
                    LoadCancelledPanel.Visibility = Visibility.Collapsed;
                    _tagFileIndex = -1;
                    ThumbnailGrid.Children.Clear();
                    _cards.Clear();
                    EmptyMessage.Visibility = Visibility.Visible;
                    UpdateNavigation();
                    ClearStatusBar();
                    RebuildSidebar();
                }
            }
            else
            {
                _tagFileIndex = _archivePath != null ? _tagFileList.IndexOf(_archivePath) : -1;
                RebuildSidebar();
            }
        }
    }

    /// <summary>
    /// 右クリックメニューの「選択したファイルを移動」サブメニューを、開くたびに移動先候補から作り直す。
    /// ヘッダーはTextBlockで渡す（文字列のままだとフォルダ名等に含まれる「_」がアクセスキー扱いされて消えるため）。
    /// </summary>
    private static void BuildMoveFilesSubmenu(MenuItem menu, int selectedCount,
        IEnumerable<(string Label, string Folder, bool Copy)> targets, Action<string, bool> onSelect)
    {
        menu.Items.Clear();
        foreach (var (label, folder, copy) in targets)
        {
            if (string.IsNullOrEmpty(folder)) continue;
            var item = new MenuItem
            {
                Header = new TextBlock { Text = copy ? $"{label}（コピー）" : label },
                ToolTip = folder
            };
            item.Click += (_, _) => onSelect(folder, copy);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "（移動先が登録されていません）" }, IsEnabled = false });
        menu.IsEnabled = selectedCount > 0;
    }

    /// <summary>
    /// ファイル一覧で複数選択したファイルを、左ペインに登録済みの移動先フォルダへまとめて移動する（タグ閲覧/タグ動画共通）。
    /// 1件ずつの移動（MoveCurrentTagFile）と同じく、ソースフォルダの対象外に出す＝タグ卒業とみなしFileEntriesは削除する。
    /// </summary>
    private async void BulkMoveTagFiles(List<string> paths, string targetFolder)
    {
        if (paths.Count == 0) return;
        if (new Dialogs.ConfirmDialog($"選択した{paths.Count}件を「{targetFolder}」へ移動しますか？") { Owner = this }.ShowDialog() != true)
            return;

        var movedPaths = await BulkTransferFilesAsync(paths, targetFolder, copy: false, graduateDomain: CurrentTagDomain);
        if (movedPaths.Count == 0) return;

        SetStatus($"{movedPaths.Count}件を移動しました → {Path.GetFileName(targetFolder)}");
        AfterTagFilesRemovedFromList(movedPaths);
    }

    /// <summary>
    /// 複数ファイルを指定フォルダへ移動/コピーする（一覧の右クリックからの一括移動用、各モード共通）。
    /// 1件ずつの移動と同じく、同名ファイルはConflictDialogで解決し、移動後に更新日時を現在時刻へ変更する。
    /// 開いているファイルが含まれる場合は、掴んだままだと移動に失敗するため先に解放する。
    /// 失敗したファイルはスキップして続行し、最後にまとめて報告する。移動/コピーできた元パスの集合を返す。
    /// graduateDomain: 指定時は移動できたファイルのタグDBエントリを削除する（タグ卒業）。
    /// </summary>
    private async Task<HashSet<string>> BulkTransferFilesAsync(List<string> paths, string targetFolder, bool copy, TagDomain? graduateDomain)
    {
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(targetFolder);
        }
        catch (Exception ex)
        {
            ShowError($"移動先フォルダを作成できませんでした:\n{ex.Message}");
            return done;
        }

        if (!copy)
        {
            if (_mode == "tagvideo")
            {
                if (_videoPath != null && paths.Contains(_videoPath, StringComparer.OrdinalIgnoreCase))
                    StopVideo(); // VLCがファイルを開いたままだと移動に失敗するため
            }
            else if (_archivePath != null && paths.Contains(_archivePath, StringComparer.OrdinalIgnoreCase))
            {
                await ReleaseArchiveLoadAsync(); // 展開中のアーカイブを開いたままだと移動に失敗するため
            }
        }

        var verb = copy ? "コピー" : "移動";
        var failures = new List<string>();
        for (int i = 0; i < paths.Count; i++)
        {
            var src = paths[i];
            var dst = Path.Combine(targetFolder, Path.GetFileName(src));
            try
            {
                if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                    continue; // 既に移動先フォルダにある

                if (File.Exists(dst))
                {
                    var resolution = ResolveConflict(src, dst);
                    if (resolution == "skip") continue;
                    if (resolution == "rename") dst = MakeUniquePath(dst);
                }

                var identity = graduateDomain != null ? GetFileIdentity(src) : null;
                var msg = $"{verb}中 ({i + 1}/{paths.Count}): {Path.GetFileName(src)}...";
                if (copy)
                    await CopyFileWithProgress(src, dst, msg);
                else
                    await MoveFileWithProgress(src, dst, msg);
                File.SetLastWriteTime(dst, DateTime.Now);

                if (identity != null)
                    TagRepository.DeleteFileEntryByIdentity(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, graduateDomain!.Value);
                done.Add(src);
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(src)}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
            ShowError($"{failures.Count}件の{verb}に失敗しました:\n" + string.Join("\n", failures.Take(10))
                + (failures.Count > 10 ? $"\n...他{failures.Count - 10}件" : ""));
        return done;
    }

    /// <summary>
    /// タグ付け・作品名変更など、ファイル一覧の並び順（_tagFileList/_tagVideoFileListの中身）は変えずに
    /// 表示内容（タグ・作品名）だけを最新化したいときに呼ぶ。ランダム等の並び順には一切触れない。
    /// </summary>
    private void RefreshCurrentTagFileListDisplay()
    {
        if (_mode == "tagvideo") RebuildTagVideoFileListPanel(forceRefreshContent: true);
        else if (_mode == "tag") RebuildTagFileListPanel(forceRefreshContent: true);
    }

    /// <summary>
    /// 「抽出モードで開く」の抽出プリセット選択メニュー。カテゴリ付きのプリセットはカテゴリごとのサブメニューにまとめる。
    /// ヘッダーはTextBlockで渡す（文字列のままだとプリセット名に含まれる「_」がアクセスキー扱いされて消えるため）。
    /// </summary>
    private void ShowExtractPresetMenuForTagFile(Button anchor)
    {
        if (_extractPresets.Count == 0)
        {
            OpenCurrentTagFileInExtractMode(_extractCurrentPreset);
            return;
        }

        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        MenuItem MakeItem(string name)
        {
            var item = new MenuItem { Header = new TextBlock { Text = name }, IsChecked = name == _extractCurrentPreset };
            item.Click += (_, _) => OpenCurrentTagFileInExtractMode(name);
            return item;
        }

        var categories = _extractPresets.Values
            .Select(p => p.Category)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        foreach (var cat in categories)
        {
            var sub = new MenuItem { Header = new TextBlock { Text = cat } };
            foreach (var (name, _) in _extractPresets.Where(p => p.Value.Category == cat))
                sub.Items.Add(MakeItem(name));
            menu.Items.Add(sub);
        }
        foreach (var (name, _) in _extractPresets.Where(p => string.IsNullOrEmpty(p.Value.Category)))
            menu.Items.Add(MakeItem(name));

        menu.IsOpen = true;
    }

    /// <summary>
    /// タグ閲覧で開いているファイルを、指定の抽出プリセットに切り替えた抽出モードで開く（ファイルは元の場所のまま）。
    /// 抽出後にタグ閲覧へ戻ると、このファイルが開き直される（SwitchModeで記憶）。
    /// </summary>
    private void OpenCurrentTagFileInExtractMode(string presetName)
    {
        var path = _archivePath;
        if (path == null) return;

        _extractCurrentPreset = presetName;
        LoadPreset(presetName, _extractPresets, ref _extractActions, ref _extractSourceFolders, ref _extractTrashFolder);
        SwitchMode("extract");
        _extractFromTagPath = path;
        _folderRoot = null;
        LoadArchive(path);
        RebuildSidebar();
        SaveStateOnly();
    }

    private void OpenTagManagerDialog()
    {
        var dlg = new Dialogs.TagManagerDialog(CurrentTagDomain) { Owner = this };
        dlg.ShowDialog();
        RebuildSidebar();
    }

    private void OpenTagPresetManagerDialog()
    {
        var dlg = new Dialogs.TagPresetManagerDialog(CurrentTagDomain, _tagPickerDialogWidth, _tagPickerDialogHeight) { Owner = this };
        dlg.ShowDialog();
        if (dlg.PickerWidth.HasValue) _tagPickerDialogWidth = dlg.PickerWidth.Value;
        if (dlg.PickerHeight.HasValue) _tagPickerDialogHeight = dlg.PickerHeight.Value;
        SaveStateOnly();
        // プリセットの「タグを編集」から新規タグを作れるので、左ペインのタグ一覧も作り直す
        RebuildSidebar();
    }

    /// <summary>「移動・削除後に次のファイルを開く」チェックボックスを追加する（タグ閲覧/タグ動画/抽出モード共通の設定）。</summary>
    private void AddOpenNextAfterRemoveCheckBox(System.Windows.Controls.Panel parent, double fontSize)
    {
        var cb = new System.Windows.Controls.CheckBox
        {
            Content = new TextBlock
            {
                Text = "移動・削除後に次のファイルを開く",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Theme.TextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = fontSize
            },
            ToolTip = "オフにすると、移動・削除した後はファイルを閉じたままにする",
            IsChecked = _openNextAfterRemove,
            Margin = new Thickness(0, 4, 0, 0)
        };
        cb.Checked += (_, _) => { _openNextAfterRemove = true; SaveStateOnly(); };
        cb.Unchecked += (_, _) => { _openNextAfterRemove = false; SaveStateOnly(); };
        parent.Children.Add(cb);
    }

    /// <summary>タグ閲覧/タグ動画共通のゴミ箱移動ボタンから呼ばれる。実処理は対象・一覧が異なるためモードごとに分岐する。</summary>
    private void DeleteCurrentTagFile()
    {
        if (_mode == "tagvideo") DeleteCurrentTagVideoToRecycleBin();
        else DeleteCurrentFileToRecycleBin();
    }

    /// <summary>
    /// 登録済みの移動先フォルダ一覧を、ラジオボタン（単一選択）＋開く/削除ボタン付きで左ペインに並べる。
    /// タグ閲覧/タグ動画で登録フォルダ・選択状態を別管理するため、対象リストと選択反映先をコールバックで受け取る。
    /// </summary>
    private void BuildMoveFolderSection(string groupName, List<string> folders, string? selectedFolder,
        Action<string> setSelected, Action addFolder, Action<string> removeFolder)
    {
        AddSidebarSeparator();
        AddSidebarLabel("移動先フォルダ（選択して📦移動）");

        if (CurrentTagFilePath != null)
        {
            var moveFileBtn = CreateSidebarButton("📦 選択フォルダへ移動", () => MoveCurrentTagFile());
            moveFileBtn.Margin = new Thickness(0, 0, 0, 4);
            LeftSidebar.Children.Add(moveFileBtn);
        }

        foreach (var folder in folders)
        {
            var f = folder;
            var block = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

            var rb = new System.Windows.Controls.RadioButton
            {
                GroupName = groupName,
                Content = new TextBlock
                {
                    Text = f,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Theme.TextBrush,
                    FontFamily = new FontFamily(Theme.FontFamily),
                    FontSize = 13
                },
                ToolTip = f,
                IsChecked = f == selectedFolder
            };
            rb.Checked += (_, _) => { setSelected(f); SaveStateOnly(); };
            block.Children.Add(rb);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 2, 0, 0) };

            var openInExplorerBtn = CreateSidebarButton("📂", () => OpenFolderInExplorer(f));
            openInExplorerBtn.Padding = new Thickness(6, 0, 6, 0);
            openInExplorerBtn.ToolTip = "エクスプローラーで開く";
            btnRow.Children.Add(openInExplorerBtn);

            var removeBtn = CreateSidebarButton("×", () => removeFolder(f));
            removeBtn.Padding = new Thickness(6, 0, 6, 0);
            removeBtn.Margin = new Thickness(2, 0, 0, 0);
            btnRow.Children.Add(removeBtn);

            block.Children.Add(btnRow);
            LeftSidebar.Children.Add(block);
        }

        var addBtn = CreateSidebarButton("📂 移動先フォルダを追加", addFolder);
        addBtn.Margin = new Thickness(0, 4, 0, 0);
        LeftSidebar.Children.Add(addBtn);
    }

    private void AddTagMoveFolder()
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        bool alreadyExists = _tagMoveFolders.Any(f => string.Equals(f, dlg.SelectedPath, StringComparison.OrdinalIgnoreCase));
        if (alreadyExists)
        {
            SetStatus("すでに登録されているフォルダです");
            return;
        }

        _tagMoveFolders.Add(dlg.SelectedPath);
        _tagMoveTargetFolder ??= dlg.SelectedPath;
        SaveStateOnly();
        RebuildSidebar();
    }

    private void RemoveTagMoveFolder(string folder)
    {
        _tagMoveFolders.Remove(folder);
        if (_tagMoveTargetFolder == folder) _tagMoveTargetFolder = _tagMoveFolders.FirstOrDefault();
        SaveStateOnly();
        RebuildSidebar();
    }

    private void AddTagVideoMoveFolder()
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        bool alreadyExists = _tagVideoMoveFolders.Any(f => string.Equals(f, dlg.SelectedPath, StringComparison.OrdinalIgnoreCase));
        if (alreadyExists)
        {
            SetStatus("すでに登録されているフォルダです");
            return;
        }

        _tagVideoMoveFolders.Add(dlg.SelectedPath);
        _tagVideoMoveTargetFolder ??= dlg.SelectedPath;
        SaveStateOnly();
        RebuildSidebar();
    }

    private void RemoveTagVideoMoveFolder(string folder)
    {
        _tagVideoMoveFolders.Remove(folder);
        if (_tagVideoMoveTargetFolder == folder) _tagVideoMoveTargetFolder = _tagVideoMoveFolders.FirstOrDefault();
        SaveStateOnly();
        RebuildSidebar();
    }

    /// <summary>
    /// 現在のファイルを、ラジオボタンで選択中の移動先フォルダへ実際に移動する。
    /// 評価モードの移動（ExecuteRatingAction等）と同じ挙動に揃える：移動後に更新日時を現在時刻へ変更し、
    /// 同名ファイルが既にある場合はサイズ比較つきのConflictDialog（上書き/リネーム/スキップ）で解決する。
    /// ゴミ箱移動・評価モードの削除移動と同じく、ソースフォルダの対象外に出す＝タグ卒業とみなし、
    /// FileEntriesは（パス更新ではなく）削除する。一覧からも除去して次のファイルへ進む。
    /// </summary>
    private async void MoveCurrentTagFile()
    {
        var oldPath = CurrentTagFilePath;
        if (oldPath == null) return;

        var targetFolder = _mode == "tagvideo" ? _tagVideoMoveTargetFolder : _tagMoveTargetFolder;
        if (string.IsNullOrEmpty(targetFolder))
        {
            MessageBox.Show("移動先フォルダが選択されていません。", "移動");
            return;
        }

        var identity = GetCurrentFileIdentity();
        var domain = CurrentTagDomain;
        var src = oldPath;
        var dst = Path.Combine(targetFolder, Path.GetFileName(src));

        try
        {
            Directory.CreateDirectory(targetFolder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            if (_mode == "tagvideo") StopVideo(); // VLCがファイルを開いたままだと移動に失敗するため
            else await ReleaseArchiveLoadAsync(); // 展開中のアーカイブを開いたままだと移動に失敗するため

            var msg = $"移動中: {Path.GetFileName(src)}...";
            await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            if (identity != null)
                TagRepository.DeleteFileEntryByIdentity(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, domain);

            SetStatus($"移動しました: {Path.GetFileName(dst)} → {Path.GetFileName(targetFolder)}");

            if (_mode == "tagvideo") AfterTagVideoFileRemovedFromList();
            else AfterTagFileRemovedFromList();
        }
        catch (Exception ex)
        {
            ShowError($"ファイルの移動に失敗しました:\n{ex.Message}");
        }
    }

    /// <summary>
    /// 現在開いているファイルの実ファイル名を変更する（タグ・作品名はそのまま引き継ぐ）。
    /// 拡張子は変更させない（種別判定を壊さないため、変更できるのは拡張子より前の部分のみ）。
    /// </summary>
    private async void RenameCurrentTagFile()
    {
        var oldPath = CurrentTagFilePath;
        if (oldPath == null) return;
        var identity = GetCurrentFileIdentity();
        var domain = CurrentTagDomain;
        var ext = Path.GetExtension(oldPath);
        var baseName = Path.GetFileNameWithoutExtension(oldPath);

        var dlg = new Dialogs.InputDialog("ファイル名変更", "新しいファイル名（拡張子なし）:", baseName) { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.InputText)) return;
        var newBaseName = dlg.InputText.Trim();
        if (newBaseName == baseName) return;

        if (newBaseName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show("ファイル名に使用できない文字が含まれています。", "ファイル名変更");
            return;
        }

        var dir = Path.GetDirectoryName(oldPath)!;
        var newPath = Path.Combine(dir, newBaseName + ext);
        if (File.Exists(newPath))
        {
            MessageBox.Show("同名のファイルが既に存在します。", "ファイル名変更");
            return;
        }

        try
        {
            if (_mode == "tagvideo") StopVideo(); // VLCがファイルを開いたままだと移動に失敗するため
            else await ReleaseArchiveLoadAsync(); // 展開中のアーカイブを開いたままだと名前変更に失敗するため
            File.Move(oldPath, newPath);
        }
        catch (Exception ex)
        {
            ShowError($"ファイル名の変更に失敗しました:\n{ex.Message}");
            return;
        }

        if (identity != null)
            TagRepository.UpdateFileEntryPath(identity.Value.Path, identity.Value.Size, identity.Value.Ticks, newPath, domain);

        SetStatus($"ファイル名を変更しました: {Path.GetFileName(newPath)}");

        if (_mode == "tagvideo")
        {
            var idx = _tagVideoFileList.IndexOf(oldPath);
            if (idx >= 0) _tagVideoFileList = [.. _tagVideoFileList.Select((p, i) => i == idx ? newPath : p)];
            PlayVideo(newPath, trackSiblings: false);
        }
        else
        {
            var idx = _tagFileList.IndexOf(oldPath);
            if (idx >= 0) _tagFileList = [.. _tagFileList.Select((p, i) => i == idx ? newPath : p)];
            _archivePath = newPath;
            UpdateNavigation();
            RebuildSidebar();
        }
    }


    // ======== RATING (昇降格) SIDEBAR ========

    private void LoadRatingPreset()
    {
        if (_ratingPresets.TryGetValue(_ratingCurrentPreset, out var preset))
            _currentRatingData = preset;
        else
            _currentRatingData = null;
    }

    private void LoadVideoRatingPreset()
    {
        if (_videoRatingPresets.TryGetValue(_videoRatingCurrentPreset, out var preset))
            _currentVideoRatingData = preset;
        else
            _currentVideoRatingData = null;
    }

    private void CloseArchiveForRating()
    {
        _archivePath = null;
        LoadCancelledPanel.Visibility = Visibility.Collapsed;
        _imageNames.Clear();
        _thumbData = null;
        _thumbnails = null;
        _thumbSrcSizes = null;
        ThumbnailGrid.Children.Clear();
        _cards.Clear();
        _selectStart = null;
        _selectEnd = null;
        _folderArchives.Clear();
        _currentArchiveIndex = -1;
        if (_viewerOpen) CloseViewer();
        EmptyMessage.Visibility = Visibility.Visible;
        UpdateNavigation();
    }

    private void BuildRatingSidebar()
    {
        // Working folder
        if (_archivePath != null)
        {
            AddSidebarLabel("作業フォルダ");
            AddSidebarText(Path.GetDirectoryName(_archivePath) ?? "");
            AddSidebarSeparator();
        }

        // Preset selection
        BuildRatingPresetSection();

        // Settings button
        var settingsBtn = CreateSidebarButton("⚙ 昇降格設定", () => OpenRatingSettings());
        settingsBtn.Margin = new Thickness(0, 4, 0, 4);
        LeftSidebar.Children.Add(settingsBtn);

        AddSidebarSeparator();

        // Judgment level selector
        BuildJudgmentLevelSelector();

        AddSidebarSeparator();

        // Action buttons
        BuildRatingActionButtons();

        AddSidebarSeparator();

        BuildUndoButton();

        // Source folder selector for current judgment level
        BuildRatingSourceFolderButtons();

        AddSidebarSeparator();

        // Delete folder display
        if (_currentRatingData != null)
            BuildTrashDisplay(_currentRatingData.DeleteFolders[_ratingJudgmentLevel]);
    }

    private void BuildRatingPresetSection()
    {
        AddSidebarLabel("プリセット");

        if (!_presetTabFilters.ContainsKey("rating"))
            _presetTabFilters["rating"] = null;

        var tabFilter = _presetTabFilters["rating"];

        if (tabFilter == null && !string.IsNullOrEmpty(_ratingCurrentPreset)
            && _ratingPresets.TryGetValue(_ratingCurrentPreset, out var curPreset)
            && !string.IsNullOrEmpty(curPreset.Category))
        {
            tabFilter = curPreset.Category;
            _presetTabFilters["rating"] = tabFilter;
        }
        tabFilter ??= "";

        var categories = _ratingPresets.Values
            .Select(p => p.Category)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .OrderBy(c => c)
            .ToList();

        if (categories.Count > 0)
        {
            var tabPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            foreach (var cat in categories)
            {
                var c = cat;
                var tab = CreateTabButton(c, tabFilter == c, () =>
                {
                    _presetTabFilters["rating"] = c;
                    RebuildSidebar();
                });
                tabPanel.Children.Add(tab);
            }
            var allTab = CreateTabButton("すべて", string.IsNullOrEmpty(tabFilter), () =>
            {
                _presetTabFilters["rating"] = "";
                RebuildSidebar();
            });
            tabPanel.Children.Add(allTab);
            LeftSidebar.Children.Add(tabPanel);
        }

        var filteredPresets = string.IsNullOrEmpty(tabFilter)
            ? _ratingPresets.Keys.ToList()
            : _ratingPresets.Where(p => p.Value.Category == tabFilter).Select(p => p.Key).ToList();

        var ratingPresetPanel = new StackPanel();
        var ratingPresetScroller = new ScrollViewer
        {
            MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 4),
            Content = ratingPresetPanel
        };
        foreach (var name in filteredPresets)
        {
            var n = name;
            var isSelected = n == _ratingCurrentPreset;
            var btn = new Button
            {
                Content = n,
                Background = isSelected ? new SolidColorBrush(Theme.AccentBrush.Color) : Theme.PanelBrush,
                Foreground = isSelected ? ContrastForeground(Theme.AccentBrush) : Theme.TextBrush,
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 14,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.Normal,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0),
            };
            btn.Click += (_, _) =>
            {
                if (n != _ratingCurrentPreset)
                {
                    _ratingCurrentPreset = n;
                    LoadRatingPreset();
                    CloseArchiveForRating();
                    ClearStatusBar();
                    SaveStateOnly();
                    RebuildSidebar();
                }
            };
            if (isSelected)
                btn.Loaded += (s, _) => ((Button)s).BringIntoView();
            ratingPresetPanel.Children.Add(btn);
        }
        LeftSidebar.Children.Add(ratingPresetScroller);

        var manageBtn = CreateSidebarButton("カテゴリ・リスト管理", () => ManageRatingPresets());
        manageBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        manageBtn.Margin = new Thickness(0, 0, 0, 4);
        LeftSidebar.Children.Add(manageBtn);
    }

    private void ManageRatingPresets()
    {
        ApplyRatingPresetManager(_ratingPresets, ref _ratingCurrentPreset, () =>
        {
            LoadRatingPreset();
            SavePresets();
            RebuildSidebar();
        });
    }

    /// <summary>
    /// Rating用プリセット管理の共通処理。PresetManagerDialogはPresetDataしか扱えないため、
    /// カテゴリだけをPresetDataに載せてダイアログに渡し、結果からRatingPresetDataを再構築する。
    /// コピー時はPresetData内のSourceFoldersの要素数でコピー元を特定し、RatingPresetDataをCloneする。
    /// </summary>
    private void ApplyRatingPresetManager(Dictionary<string, RatingPresetData> presets,
        ref string currentPreset, Action onDone)
    {
        // PresetData変換時に、コピー追跡用のマーカーとしてSourceFolders[0]にキー名を埋め込む
        var asPresetDict = presets.ToDictionary(
            kv => kv.Key,
            kv => new PresetData { Category = kv.Value.Category, SourceFolders = [kv.Key] });

        var dlg = new PresetManagerDialog(asPresetDict, currentPreset);
        dlg.Owner = this;
        if (dlg.ShowDialog() != true || dlg.Result == null) return;

        var newPresets = new Dictionary<string, RatingPresetData>();
        foreach (var (key, presetData) in dlg.Result.Presets)
        {
            // SourceFolders[0]にコピー元の名前が入っている
            var originName = presetData.SourceFolders.Count > 0 ? presetData.SourceFolders[0] : "";

            if (presets.TryGetValue(originName, out var origin))
            {
                // 同名 = そのまま or リネーム, 別名 = コピー
                var data = (originName == key) ? origin : origin.Clone();
                data.Category = presetData.Category;
                newPresets[key] = data;
            }
            else
            {
                // 完全新規
                newPresets[key] = new RatingPresetData { Category = presetData.Category };
            }
        }

        presets.Clear();
        foreach (var kv in newPresets)
            presets[kv.Key] = kv.Value;

        currentPreset = dlg.Result.CurrentPreset;
        onDone();
    }

    private void BuildJudgmentLevelSelector()
    {
        AddSidebarLabel("判定レベル");
        var panel = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };

        for (int i = 0; i <= 8; i++)
        {
            var level = i;
            var isActive = _ratingJudgmentLevel == level;
            var bg = isActive ? Theme.AccentBrush : Theme.PanelBrush;
            var btn = new Button
            {
                Content = $"{i}→{i + 1}",
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(0, 0, 2, 2),
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 12,
                Background = bg,
                Foreground = ContrastForeground(bg),
                BorderBrush = Theme.BorderBrush,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                _ratingJudgmentLevel = level;
                CloseArchiveForRating();
                ClearStatusBar();
                SaveStateOnly();
                RebuildSidebar();
            };
            panel.Children.Add(btn);
        }

        LeftSidebar.Children.Add(panel);
    }

    private void BuildRatingSourceFolderButtons()
    {
        if (_currentRatingData == null) return;

        var level = _ratingJudgmentLevel;

        // Custom source folders
        if (_currentRatingData.SourceFolders.TryGetValue(level, out var configured) && configured.Count > 0)
        {
            AddSidebarLabel("ソースフォルダ");
            foreach (var folder in configured)
                AddRatingFolderRow(folder);
        }

        // Rating folder for current level (always show)
        var ratingFolder = _currentRatingData.RatingFolders[level];
        if (!string.IsNullOrEmpty(ratingFolder))
        {
            AddSidebarLabel($"★{level} 評価中");
            AddRatingFolderRow(ratingFolder);
        }

        // Confirmed folder for current level (always show)
        var confirmedFolder = _currentRatingData.ConfirmedFolders[level];
        if (!string.IsNullOrEmpty(confirmedFolder))
        {
            AddSidebarLabel($"★{level} 確定");
            AddRatingFolderRow(confirmedFolder);
        }

        if (string.IsNullOrEmpty(ratingFolder) && string.IsNullOrEmpty(confirmedFolder)
            && (configured == null || configured.Count == 0))
        {
            AddSidebarLabel($"ソース (★{level})");
            AddSidebarText("(未設定)");
        }
    }

    private void AddRatingFolderRow(string folder)
    {
        var f = folder;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var folderBtn = CreateSidebarButton($"📂 {Path.GetFileName(f)}", () => OpenFromFolder(f));
        folderBtn.ToolTip = f;
        row.Children.Add(folderBtn);
        row.Children.Add(CreateSidebarButton("🎲", () => OpenRandomFromFolder(f)));
        LeftSidebar.Children.Add(row);
    }

    private void BuildRatingActionButtons()
    {
        if (_currentRatingData == null) return;

        var level = _ratingJudgmentLevel;
        AddSidebarLabel($"アクション (★{level}→)");

        foreach (var (label, color, action) in RatingService.Buttons)
        {
            var desc = RatingService.GetTargetDescription(level, action);
            if (desc == null) continue; // e.g., demote at rank 0

            if (action == RatingAction.CategoryMove)
            {
                var folders = RatingService.GetCategoryMoveFolders(_currentRatingData);
                if (folders.Count == 0)
                {
                    var row0 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                    var placeholderBtn = CreateSidebarButton($"{label} {desc}", () => { }, color);
                    placeholderBtn.MinWidth = 120;
                    placeholderBtn.IsEnabled = false;
                    placeholderBtn.ToolTip = "(移動先フォルダ未設定)";
                    row0.Children.Add(placeholderBtn);
                    LeftSidebar.Children.Add(row0);
                    continue;
                }

                foreach (var folder in folders)
                {
                    var f = folder;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                    var btn = CreateSidebarButton($"{label} {Path.GetFileName(f.TrimEnd('\\', '/'))}", () => ExecuteRatingAction(action, f), color);
                    btn.MinWidth = 120;
                    btn.ToolTip = f;
                    row.Children.Add(btn);
                    LeftSidebar.Children.Add(row);
                    AddSidebarText($"  → {f}");
                }
                continue;
            }

            var targetFolder = RatingService.GetTargetFolder(_currentRatingData, level, action);
            var act = action;

            var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            var btn2 = CreateSidebarButton($"{label} {desc}", () => ExecuteRatingAction(act), color);
            btn2.MinWidth = 120;
            btn2.IsEnabled = targetFolder != null;
            btn2.ToolTip = targetFolder ?? "(移動先フォルダ未設定)";
            row2.Children.Add(btn2);

            LeftSidebar.Children.Add(row2);

            if (targetFolder != null)
                AddSidebarText($"  → {targetFolder}");
        }
    }

    private async void ExecuteRatingAction(RatingAction action, string? explicitTargetFolder = null)
    {
        if (_archivePath == null || _currentRatingData == null)
        {
            SetStatus("ファイルが開かれていません");
            return;
        }

        var targetFolder = explicitTargetFolder ?? RatingService.GetTargetFolder(_currentRatingData, _ratingJudgmentLevel, action);
        if (targetFolder == null) return;

        var src = _archivePath;
        var dst = Path.Combine(targetFolder, Path.GetFileName(src));
        var deletedFileIdentity = action == RatingAction.Delete ? GetFileIdentity(src) : null;

        try
        {
            Directory.CreateDirectory(targetFolder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            var msg = $"移動中: {Path.GetFileName(src)}...";
            await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            RecordUndo(src, dst, "rating");
            SetStatus($"移動しました: {Path.GetFileName(dst)} → {Path.GetFileName(targetFolder)}");
            if (deletedFileIdentity != null)
                TagRepository.DeleteFileEntryByIdentity(deletedFileIdentity.Value.Path, deletedFileIdentity.Value.Size, deletedFileIdentity.Value.Ticks);
            AfterFileAction();
        }
        catch (Exception ex)
        {
            ShowError($"ファイル操作に失敗しました:\n{ex.Message}");
        }
    }

    private void BuildVideoRatingPresetSection()
    {
        AddSidebarLabel("プリセット");

        if (!_presetTabFilters.ContainsKey("video"))
            _presetTabFilters["video"] = null;

        var tabFilter = _presetTabFilters["video"];

        if (tabFilter == null && !string.IsNullOrEmpty(_videoRatingCurrentPreset)
            && _videoRatingPresets.TryGetValue(_videoRatingCurrentPreset, out var curPreset)
            && !string.IsNullOrEmpty(curPreset.Category))
        {
            tabFilter = curPreset.Category;
            _presetTabFilters["video"] = tabFilter;
        }
        tabFilter ??= "";

        var categories = _videoRatingPresets.Values
            .Select(p => p.Category)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .OrderBy(c => c)
            .ToList();

        if (categories.Count > 0)
        {
            var tabPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            foreach (var cat in categories)
            {
                var c = cat;
                var tab = CreateTabButton(c, tabFilter == c, () =>
                {
                    _presetTabFilters["video"] = c;
                    RebuildSidebar();
                });
                tabPanel.Children.Add(tab);
            }
            var allTab = CreateTabButton("すべて", string.IsNullOrEmpty(tabFilter), () =>
            {
                _presetTabFilters["video"] = "";
                RebuildSidebar();
            });
            tabPanel.Children.Add(allTab);
            LeftSidebar.Children.Add(tabPanel);
        }

        var filteredPresets = string.IsNullOrEmpty(tabFilter)
            ? _videoRatingPresets.Keys.ToList()
            : _videoRatingPresets.Where(p => p.Value.Category == tabFilter).Select(p => p.Key).ToList();

        var videoPresetPanel = new StackPanel();
        var videoPresetScroller = new ScrollViewer
        {
            MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 4),
            Content = videoPresetPanel
        };
        foreach (var name in filteredPresets)
        {
            var n = name;
            var isSelected = n == _videoRatingCurrentPreset;
            var btn = new Button
            {
                Content = n,
                Background = isSelected ? new SolidColorBrush(Theme.AccentBrush.Color) : Theme.PanelBrush,
                Foreground = isSelected ? ContrastForeground(Theme.AccentBrush) : Theme.TextBrush,
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 14,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.Normal,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0),
            };
            btn.Click += (_, _) =>
            {
                if (n != _videoRatingCurrentPreset)
                {
                    _videoRatingCurrentPreset = n;
                    LoadVideoRatingPreset();
                    CloseVideoForRating();
                    ClearStatusBar();
                    SaveStateOnly();
                    RebuildSidebar();
                }
            };
            if (isSelected)
                btn.Loaded += (s, _) => ((Button)s).BringIntoView();
            videoPresetPanel.Children.Add(btn);
        }
        LeftSidebar.Children.Add(videoPresetScroller);

        var manageBtn = CreateSidebarButton("カテゴリ・リスト管理", () => ManageVideoRatingPresets());
        manageBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        manageBtn.Margin = new Thickness(0, 0, 0, 4);
        LeftSidebar.Children.Add(manageBtn);
    }

    private void ManageVideoRatingPresets()
    {
        ApplyRatingPresetManager(_videoRatingPresets, ref _videoRatingCurrentPreset, () =>
        {
            LoadVideoRatingPreset();
            SavePresets();
            RebuildSidebar();
        });
    }

    private void BuildVideoJudgmentLevelSelector()
    {
        AddSidebarLabel("判定レベル");
        var panel = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };

        for (int i = 0; i <= 8; i++)
        {
            var level = i;
            var isActive = _videoRatingJudgmentLevel == level;
            var bg = isActive ? Theme.AccentBrush : Theme.PanelBrush;
            var btn = new Button
            {
                Content = $"{i}→{i + 1}",
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(0, 0, 2, 2),
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 12,
                Background = bg,
                Foreground = ContrastForeground(bg),
                BorderBrush = Theme.BorderBrush,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                _videoRatingJudgmentLevel = level;
                CloseVideoForRating();
                ClearStatusBar();
                SaveStateOnly();
                RebuildSidebar();
            };
            panel.Children.Add(btn);
        }

        LeftSidebar.Children.Add(panel);
    }

    private void OpenVideoRatingSettings()
    {
        if (_currentVideoRatingData == null) return;

        var dlg = new RatingSettingsDialog(_currentVideoRatingData.Clone(), _videoRatingJudgmentLevel);
        dlg.Owner = this;
        if (dlg.ShowDialog() == true && dlg.Result != null)
        {
            _currentVideoRatingData = dlg.Result;
            if (_videoRatingPresets.ContainsKey(_videoRatingCurrentPreset))
                _videoRatingPresets[_videoRatingCurrentPreset] = dlg.Result;
            SavePresets();
            RebuildSidebar();
        }
    }

    private void BuildVideoRatingActionButtons()
    {
        if (_currentVideoRatingData == null) return;

        var level = _videoRatingJudgmentLevel;
        AddSidebarLabel($"アクション (★{level}→)");

        foreach (var (label, color, action) in RatingService.Buttons)
        {
            var desc = RatingService.GetTargetDescription(level, action);
            if (desc == null) continue;

            if (action == RatingAction.CategoryMove)
            {
                var folders = RatingService.GetCategoryMoveFolders(_currentVideoRatingData);
                if (folders.Count == 0)
                {
                    var row0 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                    var placeholderBtn = CreateSidebarButton($"{label} {desc}", () => { }, color);
                    placeholderBtn.MinWidth = 120;
                    placeholderBtn.IsEnabled = false;
                    placeholderBtn.ToolTip = "(移動先フォルダ未設定)";
                    row0.Children.Add(placeholderBtn);
                    LeftSidebar.Children.Add(row0);
                    continue;
                }

                foreach (var folder in folders)
                {
                    var f = folder;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                    var btn = CreateSidebarButton($"{label} {Path.GetFileName(f.TrimEnd('\\', '/'))}", () => ExecuteVideoRatingAction(action, f), color);
                    btn.MinWidth = 120;
                    btn.ToolTip = f;
                    row.Children.Add(btn);
                    LeftSidebar.Children.Add(row);
                    AddSidebarText($"  → {f}");
                }
                continue;
            }

            var targetFolder = RatingService.GetTargetFolder(_currentVideoRatingData, level, action);
            var act = action;

            var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            var btn2 = CreateSidebarButton($"{label} {desc}", () => ExecuteVideoRatingAction(act), color);
            btn2.MinWidth = 120;
            btn2.IsEnabled = targetFolder != null;
            btn2.ToolTip = targetFolder ?? "(移動先フォルダ未設定)";
            row2.Children.Add(btn2);

            LeftSidebar.Children.Add(row2);

            if (targetFolder != null)
                AddSidebarText($"  → {targetFolder}");
        }
    }

    private void BuildVideoRatingSourceFolderButtons()
    {
        if (_currentVideoRatingData == null) return;

        var level = _videoRatingJudgmentLevel;

        // Custom source folders
        if (_currentVideoRatingData.SourceFolders.TryGetValue(level, out var configured) && configured.Count > 0)
        {
            AddSidebarLabel("ソースフォルダ");
            foreach (var folder in configured)
                AddVideoRatingFolderRow(folder);
        }

        // Rating folder for current level
        var ratingFolder = _currentVideoRatingData.RatingFolders[level];
        if (!string.IsNullOrEmpty(ratingFolder))
        {
            AddSidebarLabel($"★{level} 評価中");
            AddVideoRatingFolderRow(ratingFolder);
        }

        // Confirmed folder for current level
        var confirmedFolder = _currentVideoRatingData.ConfirmedFolders[level];
        if (!string.IsNullOrEmpty(confirmedFolder))
        {
            AddSidebarLabel($"★{level} 確定");
            AddVideoRatingFolderRow(confirmedFolder);
        }

        if (string.IsNullOrEmpty(ratingFolder) && string.IsNullOrEmpty(confirmedFolder)
            && (configured == null || configured.Count == 0))
        {
            AddSidebarLabel($"ソース (★{level})");
            AddSidebarText("(未設定)");
        }
    }

    private void AddVideoRatingFolderRow(string folder)
    {
        var f = folder;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var folderBtn = CreateSidebarButton($"📂 {Path.GetFileName(f)}", () => OpenVideoFromFolder(f));
        folderBtn.ToolTip = f;
        row.Children.Add(folderBtn);
        row.Children.Add(CreateSidebarButton("🎲", () => OpenRandomVideoFromFolder(f)));
        LeftSidebar.Children.Add(row);
    }

    private async void ExecuteVideoRatingAction(RatingAction action, string? explicitTargetFolder = null)
    {
        if (_videoPath == null || _currentVideoRatingData == null)
        {
            SetStatus("動画が開かれていません");
            return;
        }

        var targetFolder = explicitTargetFolder ?? RatingService.GetTargetFolder(_currentVideoRatingData, _videoRatingJudgmentLevel, action);
        if (targetFolder == null) return;

        var src = _videoPath;
        var dst = Path.Combine(targetFolder, Path.GetFileName(src));
        var deletedFileIdentity = action == RatingAction.Delete ? GetFileIdentity(src) : null;

        try
        {
            Directory.CreateDirectory(targetFolder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            StopVideo();

            var msg = $"移動中: {Path.GetFileName(src)}...";
            await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            RecordUndo(src, dst, "video");
            SetStatus($"移動しました: {Path.GetFileName(dst)} → {Path.GetFileName(targetFolder)}");
            if (deletedFileIdentity != null)
                TagRepository.DeleteFileEntryByIdentity(deletedFileIdentity.Value.Path, deletedFileIdentity.Value.Size, deletedFileIdentity.Value.Ticks);
            AfterVideoAction();
        }
        catch (Exception ex)
        {
            ShowError($"ファイル操作に失敗しました:\n{ex.Message}");
        }
    }

    private void CloseVideoForRating()
    {
        if (_videoPath != null)
        {
            StopVideo();
            _videoPath = null;
            VideoOverlay.Visibility = Visibility.Collapsed;
        }
        _videoFiles.Clear();
        _currentVideoIndex = -1;
        EmptyMessage.Visibility = Visibility.Visible;
    }

    private void OpenRatingSettings()
    {
        if (_currentRatingData == null) return;

        var dlg = new RatingSettingsDialog(_currentRatingData.Clone(), _ratingJudgmentLevel);
        dlg.Owner = this;
        if (dlg.ShowDialog() == true && dlg.Result != null)
        {
            _currentRatingData = dlg.Result;
            if (_ratingPresets.ContainsKey(_ratingCurrentPreset))
                _ratingPresets[_ratingCurrentPreset] = dlg.Result;
            SavePresets();
            RebuildSidebar();
        }
    }

    // Sidebar helpers
    private void AddSidebarLabel(string text, System.Windows.Controls.Panel? target = null, double fontSize = 14, double marginTop = 4, double marginBottom = 4)
    {
        (target ?? LeftSidebar).Children.Add(new TextBlock
        {
            Text = text,
            Foreground = Theme.TextBrush,
            FontFamily = new FontFamily(Theme.FontFamily),
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, marginTop, 0, marginBottom)
        });
    }

    private void AddSidebarText(string text, System.Windows.Controls.Panel? target = null, double fontSize = 14)
    {
        (target ?? LeftSidebar).Children.Add(new TextBlock
        {
            Text = text,
            Foreground = Theme.SubtextBrush,
            FontFamily = new FontFamily(Theme.FontFamily),
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
    }

    private void AddSidebarSeparator(System.Windows.Controls.Panel? target = null, double margin = 8)
    {
        (target ?? LeftSidebar).Children.Add(new Border
        {
            Height = 1,
            Background = Theme.BorderBrush,
            Margin = new Thickness(0, margin, 0, margin)
        });
    }

    /// <summary>背景色の輝度に応じて白/黒テキストを返す</summary>
    private static System.Windows.Media.Brush ContrastForeground(System.Windows.Media.Brush bg)
    {
        if (bg is SolidColorBrush scb)
        {
            var c = scb.Color;
            var luminance = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            return luminance < 140 ? Brushes.White : Brushes.Black;
        }
        return Theme.TextBrush;
    }

    private Button CreateSidebarButton(string text, Action onClick, string? bgColor = null)
    {
        System.Windows.Media.Brush bgBrush;
        System.Windows.Media.Brush fgBrush;
        if (bgColor != null)
        {
            bgBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgColor)!);
            fgBrush = ContrastForeground(bgBrush);
        }
        else
        {
            bgBrush = Theme.PanelBrush;
            fgBrush = ContrastForeground(bgBrush);
        }
        var btn = new Button
        {
            Content = text,
            FontFamily = new FontFamily("Segoe UI Emoji, Yu Gothic UI"),
            FontSize = 14,
            FontWeight = bgColor != null ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2),
            Cursor = Cursors.Hand,
            Background = bgBrush,
            Foreground = fgBrush,
            BorderBrush = Theme.BorderBrush,
            BorderThickness = new Thickness(1)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>
    /// サイドバーのボタンを「押せない」表示にする。IsEnabled=falseだと標準テンプレートが背景を白っぽく塗り替えて
    /// テーマから浮くため、背景色はそのままに薄く表示してクリック・フォーカスだけ受け付けなくする。
    /// </summary>
    private static void DisableSidebarButton(Button btn)
    {
        btn.IsHitTestVisible = false;
        btn.Focusable = false;
        btn.Opacity = 0.45;
    }

    // ======== PRESET SECTION ========

    private void BuildPresetSection(string presetName, Dictionary<string, PresetData> presets,
        Action<string> onLoad, Action onManage)
    {
        AddSidebarLabel("プリセット");

        // モードごとのタブフィルタ
        if (!_presetTabFilters.ContainsKey(_mode))
            _presetTabFilters[_mode] = null;

        var tabFilter = _presetTabFilters[_mode];

        // 初期表示時: 現在のプリセットのカテゴリにタブを合わせる
        if (tabFilter == null && !string.IsNullOrEmpty(presetName)
            && presets.TryGetValue(presetName, out var curPreset)
            && !string.IsNullOrEmpty(curPreset.Category))
        {
            tabFilter = curPreset.Category;
            _presetTabFilters[_mode] = tabFilter;
        }
        tabFilter ??= "";

        var categories = presets.Values
            .Select(p => p.Category)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .OrderBy(c => c)
            .ToList();

        // Determine active tab from current preset's category
        string activeTab = "";
        if (!string.IsNullOrEmpty(presetName) && presets.TryGetValue(presetName, out var currentData))
            activeTab = currentData.Category ?? "";

        // Category tabs
        if (categories.Count > 0)
        {
            var tabPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };

            foreach (var cat in categories)
            {
                var c = cat;
                var tab = CreateTabButton(c, tabFilter == c, () =>
                {
                    _presetTabFilters[_mode] = c;
                    RebuildSidebar();
                });
                tabPanel.Children.Add(tab);
            }

            // "すべて" tab at the end
            var allTab = CreateTabButton("すべて", string.IsNullOrEmpty(tabFilter), () =>
            {
                _presetTabFilters[_mode] = "";
                RebuildSidebar();
            });
            tabPanel.Children.Add(allTab);

            LeftSidebar.Children.Add(tabPanel);
        }

        // Preset list filtered by active tab
        var filteredPresets = string.IsNullOrEmpty(tabFilter)
            ? presets.Keys.ToList()
            : presets.Where(p => p.Value.Category == tabFilter).Select(p => p.Key).ToList();

        var presetPanel = new StackPanel();
        var presetScroller = new ScrollViewer
        {
            MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 4),
            Content = presetPanel
        };

        foreach (var name in filteredPresets)
        {
            var n = name;
            var isSelected = n == presetName;
            var bg = isSelected ? new SolidColorBrush(Theme.AccentBrush.Color) : Theme.PanelBrush;
            var fg = isSelected ? ContrastForeground(Theme.AccentBrush) : Theme.TextBrush;
            var btn = new Button
            {
                Content = n,
                Background = bg,
                Foreground = fg,
                FontFamily = new FontFamily("Yu Gothic UI"),
                FontSize = 14,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.Normal,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0),
            };
            btn.Click += (_, _) => { if (n != presetName) onLoad(n); };
            if (isSelected)
                btn.Loaded += (s, _) => ((Button)s).BringIntoView();
            presetPanel.Children.Add(btn);
        }

        LeftSidebar.Children.Add(presetScroller);

        var manageBtn = CreateSidebarButton("カテゴリ・リスト管理", onManage);
        manageBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        manageBtn.Margin = new Thickness(0, 0, 0, 4);
        LeftSidebar.Children.Add(manageBtn);
    }

    private Dictionary<string, string?> _presetTabFilters = new(); // mode -> filter (null=未初期化, ""=すべて)

    private Button CreateTabButton(string label, bool isActive, Action onClick)
    {
        var bg = isActive ? Theme.AccentBrush : Theme.PanelBrush;
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 2, 2),
            FontFamily = new System.Windows.Media.FontFamily("Yu Gothic UI"),
            FontSize = 13,
            Background = bg,
            Foreground = ContrastForeground(bg),
            BorderBrush = Theme.BorderBrush,
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }


    private void ManagePresets(ref string currentPreset, ref Dictionary<string, PresetData> presets,
        ref List<ActionItem> actions, ref List<string> folders, ref string trash, bool isVideo = false)
    {
        var dlg = new PresetManagerDialog(presets, currentPreset);
        dlg.Owner = this;
        if (dlg.ShowDialog() == true && dlg.Result != null)
        {
            presets = dlg.Result.Presets;
            // カレントプリセットが変わった場合（リネーム・削除）に追従
            if (currentPreset != dlg.Result.CurrentPreset)
            {
                currentPreset = dlg.Result.CurrentPreset;
                LoadPreset(currentPreset, presets, ref actions, ref folders, ref trash, isVideo);
            }
            // プリセットデータ（カテゴリ変更含む）と順序を保存
            SavePresets();
            RebuildSidebar();
        }
    }

    // ======== SETTINGS DIALOG ========

    private void OpenSettings(List<ActionItem> actions, List<string> folders, string trashFolder,
        string folderTitle, bool isVideo, Action<SettingsResult> onApply)
    {
        var dlg = new SettingsDialog(actions, folders, trashFolder, folderTitle, isVideo);
        dlg.Owner = this;
        if (dlg.ShowDialog() == true)
        {
            var r = dlg.Result;
            var applied = new SettingsResult();

            if (r.ActionsSaved) applied.Actions = r.Actions;
            else applied.Actions = actions;

            if (r.FoldersSaved) applied.Folders = r.Folders;
            else applied.Folders = folders;

            if (r.TrashSaved) applied.TrashFolder = r.TrashFolder;
            else applied.TrashFolder = trashFolder;

            applied.ActionsSaved = r.ActionsSaved;
            applied.FoldersSaved = r.FoldersSaved;
            applied.TrashSaved = r.TrashSaved;

            onApply(applied);

            // Save only the sections that were saved in the dialog
            if (r.ActionsSaved || r.FoldersSaved || r.TrashSaved)
            {
                SavePresets();
            }
            RebuildSidebar();
        }
    }

    // ======== SIDEBAR ACTION BUTTONS (execute only) ========

    private void BuildActionButtons(List<ActionItem> actions, Action<ActionItem> onExecute, bool disableMoves = false)
    {
        AddSidebarLabel("評価アクション");

        for (int i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };

            var actionBtn = CreateSidebarButton(action.Label, () => onExecute(action), action.Color);
            actionBtn.MinWidth = 80;
            actionBtn.ToolTip = string.IsNullOrEmpty(action.Folder) ? "(フォルダ未設定)" : action.Folder;
            if (disableMoves && !action.Copy) actionBtn.IsEnabled = false;
            row.Children.Add(actionBtn);

            var modeText = new TextBlock
            {
                Text = action.Copy ? " 複製" : " 移動",
                Foreground = Theme.SubtextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };
            row.Children.Add(modeText);

            LeftSidebar.Children.Add(row);

            // Show folder path below the button
            if (!string.IsNullOrEmpty(action.Folder))
            {
                AddSidebarText($"  → {action.Folder}");
            }
        }
    }

    private void BuildTrashDisplay(string trashFolder)
    {
        AddSidebarLabel("ゴミ箱フォルダ");
        if (!string.IsNullOrEmpty(trashFolder))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = trashFolder,
                Foreground = Theme.SubtextBrush,
                FontFamily = new FontFamily(Theme.FontFamily),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 200
            });
            row.Children.Add(CreateSidebarButton("📂", () =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", trashFolder.Replace('/', '\\')); } catch { }
            }));
            LeftSidebar.Children.Add(row);
        }
        else
        {
            AddSidebarText("(未設定)");
        }
    }

    // ======== SIDEBAR FOLDER BUTTONS (open only) ========

    private void BuildFolderButtons(string title, List<string> folders,
        Action<string> onOpen, Action<string> onRandom)
    {
        AddSidebarLabel(title);

        for (int i = 0; i < folders.Count; i++)
        {
            var folder = folders[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };

            var folderBtn = CreateSidebarButton($"📂 {Path.GetFileName(folder)}", () => onOpen(folder));
            folderBtn.ToolTip = folder;
            row.Children.Add(folderBtn);

            row.Children.Add(CreateSidebarButton("🎲", () => onRandom(folder)));

            LeftSidebar.Children.Add(row);
        }
    }

    private void AddSourceFolder(List<string> folders)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            folders.Add(dlg.SelectedPath);
            RebuildSidebar();
        }
    }

    /// <summary>タグモードのソースフォルダ追加。完全に同じパスの重複登録を防ぐ（親子重複はスキャン側で除去）。</summary>
    private void AddTagSourceFolder()
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        string normalized;
        try { normalized = Path.GetFullPath(dlg.SelectedPath).TrimEnd('\\', '/'); }
        catch { normalized = dlg.SelectedPath; }

        bool alreadyExists = _tagSourceFolders.Any(f =>
        {
            try { return string.Equals(Path.GetFullPath(f).TrimEnd('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase); }
            catch { return string.Equals(f, dlg.SelectedPath, StringComparison.OrdinalIgnoreCase); }
        });
        if (alreadyExists)
        {
            SetStatus("すでに登録されているフォルダです");
            return;
        }

        _tagSourceFolders.Add(dlg.SelectedPath);
        SaveStateOnly();
        RebuildSidebar();
    }

    private void MoveTagSourceFolder(string folder, int delta)
    {
        int idx = _tagSourceFolders.IndexOf(folder);
        if (idx < 0) return;
        int newIdx = idx + delta;
        if (newIdx < 0 || newIdx >= _tagSourceFolders.Count) return;

        (_tagSourceFolders[idx], _tagSourceFolders[newIdx]) = (_tagSourceFolders[newIdx], _tagSourceFolders[idx]);
        SaveStateOnly();
        RebuildSidebar();
    }

    private void AddTagVideoSourceFolder()
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        string normalized;
        try { normalized = Path.GetFullPath(dlg.SelectedPath).TrimEnd('\\', '/'); }
        catch { normalized = dlg.SelectedPath; }

        bool alreadyExists = _tagVideoSourceFolders.Any(f =>
        {
            try { return string.Equals(Path.GetFullPath(f).TrimEnd('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase); }
            catch { return string.Equals(f, dlg.SelectedPath, StringComparison.OrdinalIgnoreCase); }
        });
        if (alreadyExists)
        {
            SetStatus("すでに登録されているフォルダです");
            return;
        }

        _tagVideoSourceFolders.Add(dlg.SelectedPath);
        SaveStateOnly();
        RebuildSidebar();
    }

    private void MoveTagVideoSourceFolder(string folder, int delta)
    {
        int idx = _tagVideoSourceFolders.IndexOf(folder);
        if (idx < 0) return;
        int newIdx = idx + delta;
        if (newIdx < 0 || newIdx >= _tagVideoSourceFolders.Count) return;

        (_tagVideoSourceFolders[idx], _tagVideoSourceFolders[newIdx]) = (_tagVideoSourceFolders[newIdx], _tagVideoSourceFolders[idx]);
        SaveStateOnly();
        RebuildSidebar();
    }

    private void OpenFolderInExplorer(string folder)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"エクスプローラーを開けませんでした: {ex.Message}");
        }
    }

    /// <summary>現在開いているファイルをエクスプローラーで選択状態にして開く。tagvideoモードでは再生中の動画を対象にする。</summary>
    private void OpenCurrentFileLocationInExplorer()
    {
        var path = CurrentTagFilePath;
        if (path == null) return;
        OpenFileLocationInExplorer(path);
    }

    /// <summary>指定ファイルを、Windowsでその拡張子に関連付けられた既定のプログラムで開く。</summary>
    private void OpenWithDefaultProgram(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"既定のプログラムで開けませんでした: {ex.Message}");
        }
    }

    /// <summary>指定ファイルをエクスプローラーで選択状態にして開く。</summary>
    private void OpenFileLocationInExplorer(string path)
    {
        try
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex)
        {
            SetStatus($"エクスプローラーを開けませんでした: {ex.Message}");
        }
    }

    // ======== OPEN / LOAD ========

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == "video")
        {
            OpenVideoFile();
            return;
        }

        if (_mode == "image")
        {
            var fbd = new System.Windows.Forms.FolderBrowserDialog();
            if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                LoadImageFolder(fbd.SelectedPath);
            return;
        }

        // tag mode falls through here: same archive-open dialog as extract/rating mode
        var dlg = new OpenFileDialog
        {
            Filter = "アーカイブ|*.zip;*.rar;*.7z;*.cbz;*.cbr|すべて|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            _folderRoot = null;
            LoadArchive(dlg.FileName);
        }
    }

    private void OpenFromFolder(string folder)
    {
        var dlg = new OpenFileDialog
        {
            InitialDirectory = folder.Replace('/', '\\'),
            Filter = "アーカイブ|*.zip;*.rar;*.7z;*.cbz;*.cbr|すべて|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            _folderRoot = folder;
            LoadArchive(dlg.FileName);
        }
    }

    private void OpenRandomFromFolder(string folder)
    {
        _folderRoot = folder;
        try
        {
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Theme.ArchiveExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToArray();
            if (files.Length > 0)
            {
                var rnd = new Random();
                LoadArchive(files[rnd.Next(files.Length)]);
                // ランダムソート時はリスト1個目を開く
                if (_folderSort == "random" && _folderArchives.Count > 0 && _currentArchiveIndex != 0)
                    LoadArchive(_folderArchives[0]);
            }
            else
            {
                SetStatus($"フォルダ内に対象ファイルがありません: {Path.GetFileName(folder)}");
            }
        }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); }
    }

    private async void LoadArchive(string path, bool keepViewer = false)
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _archiveLoadCts = _loadCts;

        _archivePath = path;
        _selectStart = null;
        _selectEnd = null;
        _selectionConfirmed = false;

        EmptyMessage.Visibility = Visibility.Collapsed;
        LoadCancelledPanel.Visibility = Visibility.Collapsed;
        LoadProgress.Value = 0;
        ProgressText.Text = "読み込み中...";
        BtnCancelLoad.Visibility = _mode == "tag" ? Visibility.Visible : Visibility.Collapsed;
        ProgressOverlay.Visibility = Visibility.Visible;
        if (!keepViewer) CloseViewer();
        ThumbnailGrid.Children.Clear();
        _cards.Clear();

        // Build folder file list
        BuildFolderArchives();
        // 検索結果に含まれるファイルを開いた場合は、前後移動を検索結果の並びで行う
        if (_mode == "extract") _extractFileIndex = IndexOfExtractFile(path);
        UpdateNavigation();

        // タグモードでは展開完了を待たずに左ペイン（作品名・タグ・移動）を新しいファイルに切り替え、
        // 展開中やキャンセル後でもこのファイルに対してタグ付け・移動ができるようにする
        if (_mode == "tag")
        {
            RebuildSidebar();
            RefreshCurrentTagFileListDisplay();
        }
        else if (_mode == "extract")
        {
            RebuildExtractFileListPanel(forceRefreshContent: true);
        }

        SetStatus($"読み込み中: {Path.GetFileName(path)}");

        try
        {
            var loadTask = Task.Run(() =>
            {
                // Step 1: Read all raw image data from archive sequentially (thread-safe)
                // 読み終えたらすぐ閉じる（サムネイル生成中もファイルをロックし続けないように）
                List<string> names;
                var rawImages = Array.Empty<byte[]?>();
                using (var archive = ArchiveFactory.Open(path))
                {
                    names = archive.GetImageNames();
                    if (ct.IsCancellationRequested) return;

                    Dispatcher.Invoke(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        _imageNames = names;
                        LoadProgress.Maximum = names.Count;
                    });

                    rawImages = new byte[]?[names.Count];
                    for (int i = 0; i < names.Count; i++)
                    {
                        if (ct.IsCancellationRequested) return;
                        try { rawImages[i] = archive.ReadEntry(names[i], ct); }
                        catch { rawImages[i] = null; }

                        var done = i + 1;
                        if (done % 5 == 0 || done == names.Count)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (ct.IsCancellationRequested) return;
                                LoadProgress.Value = done;
                                ProgressText.Text = $"展開中... {done}/{names.Count}";
                            });
                        }
                    }
                }

                // Step 2: Generate thumbnails in parallel (no archive access needed)
                var data = new byte[]?[names.Count];
                int count = 0;
                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                    CancellationToken = ct
                };

                Parallel.For(0, names.Count, parallelOpts, i =>
                {
                    if (rawImages[i] != null)
                        data[i] = ThumbnailService.GenerateThumbnailBytes(rawImages[i]!, names[i]);

                    rawImages[i] = null; // Release original data immediately

                    var c = Interlocked.Increment(ref count);
                    if (c % 5 == 0 || c == names.Count)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            LoadProgress.Value = c;
                            ProgressText.Text = $"サムネイル生成中... {c}/{names.Count}";
                        });
                    }
                });

                if (ct.IsCancellationRequested) return;

                Dispatcher.Invoke(() =>
                {
                    // ここに来るまでの間にキャンセルボタンが押されていたら、キャンセル後の表示を上書きしない
                    if (ct.IsCancellationRequested) return;
                    _thumbData = data;
                    BuildThumbnails();
                    RebuildGrid();
                    ProgressOverlay.Visibility = Visibility.Collapsed;
                    SetStatus($"{Path.GetFileName(path)} — {names.Count}枚");
                    UpdateFileSize(path);
                    UpdateNavigation();
                    RebuildSidebar();
                    RefreshCurrentTagFileListDisplay(); // ファイル一覧の「今開いている」マークを更新（_tagFileListの並び順自体は変えない）

                    // If viewer was open, show first image of new archive
                    if (keepViewer && _viewerOpen && _imageNames.Count > 0)
                    {
                        _viewerIndex = 0;
                        ViewerSlider.Maximum = _imageNames.Count - 1;
                        _sliderUpdating = true;
                        ViewerSlider.Value = 0;
                        _sliderUpdating = false;
                        LoadViewerImage(0);
                    }
                });
            }, ct);
            _archiveLoadTask = loadTask;
            await loadTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (ct.IsCancellationRequested) { } // キャンセル済み（別ファイルへの切替含む）の読み込みのエラーは無視
        catch (Exception ex)
        {
            ProgressOverlay.Visibility = Visibility.Collapsed;
            SetStatus($"エラー: {ex.Message}");
            ShowError($"アーカイブの読み込みに失敗しました:\n{ex.Message}");
        }
    }

    /// <summary>展開中（キャンセル要求前）のアーカイブ読み込みがあるか。</summary>
    private bool IsArchiveLoading =>
        _archiveLoadTask is { IsCompleted: false } && _archiveLoadCts is { IsCancellationRequested: false };

    private void BtnCancelLoad_Click(object sender, RoutedEventArgs e) => CancelArchiveLoad();

    /// <summary>キャンセル後の「再展開」ボタン。開いたままのファイルを最初から読み込み直す。</summary>
    private void BtnReloadArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_archivePath != null) LoadArchive(_archivePath);
    }

    /// <summary>
    /// 展開を中止する。ファイルは「開いている」状態のまま残す（_archivePathは維持）ので、
    /// 左ペインからのタグ付け・作品名入力・移動や、再展開がそのまま行える。
    /// 途中まで読んだ画像は破棄し、前のファイルのサムネイル等が残らないようにする。
    /// </summary>
    private void CancelArchiveLoad()
    {
        if (!IsArchiveLoading) return;
        _archiveLoadCts!.Cancel();

        ProgressOverlay.Visibility = Visibility.Collapsed;
        CloseViewer();
        ThumbnailGrid.Children.Clear();
        _cards.Clear();
        // バックグラウンド側が参照中の可能性があるのでClear()せず差し替える
        _imageNames = [];
        _thumbData = null;
        _thumbnails = null;
        _thumbSrcSizes = null;
        _selectStart = null;
        _selectEnd = null;

        LoadCancelledPanel.Visibility = Visibility.Visible;
        if (_archivePath != null)
        {
            SetStatus($"展開をキャンセルしました: {Path.GetFileName(_archivePath)}");
            UpdateFileSize(_archivePath);
        }
        UpdateNavigation();
    }

    /// <summary>
    /// 現在のアーカイブを移動・削除・名前変更する直前に呼ぶ。展開中なら中止し、
    /// バックグラウンドの読み込みがアーカイブを閉じ終えるまで待つ（開いたままだとファイル操作が失敗するため）。
    /// </summary>
    private async Task ReleaseArchiveLoadAsync()
    {
        CancelArchiveLoad();
        var task = _archiveLoadTask;
        if (task is { IsCompleted: false })
        {
            try { await task; } catch { }
        }
    }

    // ======== IMAGE FOLDER LOADING ========

    private async void LoadImageFolder(string folderPath)
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _imageFolderPath = folderPath;
        _archivePath = null;
        LoadCancelledPanel.Visibility = Visibility.Collapsed;
        _selectStart = null;
        _selectEnd = null;
        _selectionConfirmed = false;

        EmptyMessage.Visibility = Visibility.Collapsed;
        BtnCancelLoad.Visibility = Visibility.Collapsed;
        ProgressOverlay.Visibility = Visibility.Visible;
        ViewerOverlay.Visibility = Visibility.Collapsed;
        _viewerOpen = false;
        ThumbnailGrid.Children.Clear();
        _cards.Clear();

        UpdateNavigation();
        SetStatus($"読み込み中: {Path.GetFileName(folderPath)}");

        try
        {
            await Task.Run(() =>
            {
                // Step 1: Enumerate and sort image files
                var files = Directory.GetFiles(folderPath, "*", SearchOption.AllDirectories)
                    .Where(f => Theme.ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .ToList();

                if (ct.IsCancellationRequested) return;

                // Sort
                files = SortFiles(files, _folderSort, _folderSortDir, byFileName: true);

                var names = files.Select(f => Path.GetFileName(f)).ToList();

                Dispatcher.Invoke(() =>
                {
                    _imagePaths = files;
                    _imageNames = names;
                    LoadProgress.Maximum = files.Count;
                });

                // Step 2: Generate thumbnails in parallel
                var data = new byte[]?[files.Count];
                int count = 0;
                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                    CancellationToken = ct
                };

                Parallel.For(0, files.Count, parallelOpts, i =>
                {
                    try
                    {
                        var raw = File.ReadAllBytes(files[i]);
                        data[i] = ThumbnailService.GenerateThumbnailBytes(raw, files[i]);
                    }
                    catch { data[i] = null; }

                    var c = Interlocked.Increment(ref count);
                    if (c % 5 == 0 || c == files.Count)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            LoadProgress.Value = c;
                            ProgressText.Text = $"読み込み中... {c}/{files.Count}";
                        });
                    }
                });

                if (ct.IsCancellationRequested) return;

                Dispatcher.Invoke(() =>
                {
                    _thumbData = data;
                    BuildThumbnails();
                    RebuildGrid();
                    ProgressOverlay.Visibility = Visibility.Collapsed;
                    SetStatus($"{Path.GetFileName(folderPath)} — {names.Count}枚");
                    TxtFileSize.Text = "";
                    TxtFileDates.Text = "";
                    TxtFileCounter.Text = "";
                    UpdateNavigation();
                    // ランダム時は1枚目を選択
                    if (_folderSort == "random" && _cards.Count > 0)
                    {
                        _selectStart = 0;
                        _selectEnd = null;
                        UpdateSelectionVisuals();
                        _cards[0].BringIntoView();
                    }
                });
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ProgressOverlay.Visibility = Visibility.Collapsed;
            SetStatus($"エラー: {ex.Message}");
            ShowError($"画像フォルダの読み込みに失敗しました:\n{ex.Message}");
        }
    }

    private void BuildThumbnails()
    {
        if (_thumbData == null) return;
        var data = _thumbData;
        var bitmaps = new BitmapSource?[data.Length];
        var sizes = new (int W, int H)[data.Length];
        int size = _thumbSize;
        string orient = _cardOrient;

        // 生成物はFreeze済みなので並列デコードして構わない（従来はUIスレッド上の直列ループ）
        Parallel.For(0, data.Length,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
            i =>
            {
                if (data[i] == null) return;
                bitmaps[i] = ThumbnailService.CreateDisplayThumbnail(data[i]!, size, orient, out int w, out int h);
                sizes[i] = (w, h);
            });

        _thumbnails = bitmaps;
        _thumbSrcSizes = sizes;
    }

    private void RebuildGrid()
    {
        ThumbnailGrid.Children.Clear();
        _cards.Clear();

        if (_thumbnails == null) return;

        int thumbW = _cardOrient == "portrait" ? _thumbSize * 2 / 3 : _thumbSize;
        int cardW = thumbW + 32;

        for (int i = 0; i < _imageNames.Count; i++)
        {
            var card = new ImageCard();
            var filename = Path.GetFileName(_imageNames[i]);
            var srcSize = _thumbSrcSizes != null && _thumbSrcSizes.Length > i ? _thumbSrcSizes[i] : (0, 0);
            card.Setup(i, filename, _thumbnails.Length > i ? _thumbnails[i] : null,
                       srcSize.Item1, srcSize.Item2, _thumbSize, _cardOrient);
            card.Width = cardW;
            card.CardClicked += OnCardClicked;
            card.CardDoubleClicked += OnCardDoubleClicked;
            _cards.Add(card);
            ThumbnailGrid.Children.Add(card);
        }

        UpdateSelectionVisuals();
        UpdateSelectionInfo();
        GridScroller.ScrollToTop();
    }

    // ======== SELECTION ========

    private void OnCardClicked(int index, MouseButtonEventArgs e)
    {
        // タッチモードでは選択を使わず、タップ（指を離したとき）で1枚表示を開く。TouchGrid_Upが処理する
        if (_touchMode) return;

        if (_mode == "image")
        {
            // Image mode: single selection only
            _selectStart = index;
            _selectEnd = null;
            _selectionConfirmed = false;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _selectStart.HasValue)
        {
            _selectEnd = index;
            _selectionConfirmed = true;
        }
        else
        {
            _selectStart = index;
            _selectEnd = null;
            _selectionConfirmed = false;
        }
        UpdateSelectionVisuals();
        UpdateSelectionInfo();
    }

    private void OnCardDoubleClicked(int index)
    {
        if (_touchMode) return; // 1回目のタップで開いている
        OpenViewer(index);
    }

    private void UpdateSelectionVisuals()
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            bool selected = false;
            bool isRange = false;
            if (_selectStart.HasValue)
            {
                if (_selectEnd.HasValue)
                {
                    int s = Math.Min(_selectStart.Value, _selectEnd.Value);
                    int e = Math.Max(_selectStart.Value, _selectEnd.Value);
                    selected = i >= s && i <= e;
                    isRange = true;
                }
                else
                {
                    selected = i == _selectStart.Value;
                }
            }
            _cards[i].SetSelected(selected, isRange);
        }
    }

    private void UpdateSelectionInfo()
    {
        if (_selectStart.HasValue && _selectEnd.HasValue)
        {
            int s = Math.Min(_selectStart.Value, _selectEnd.Value);
            int e = Math.Max(_selectStart.Value, _selectEnd.Value);
            int count = e - s + 1;
            TxtSelectionInfo.Text = $"選択: #{s + 1} 〜 #{e + 1} ({count}枚)";
        }
        else if (_selectStart.HasValue)
        {
            TxtSelectionInfo.Text = $"選択: #{_selectStart.Value + 1}";
        }
        else
        {
            TxtSelectionInfo.Text = "";
        }
    }

    private void BtnClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectStart = null;
        _selectEnd = null;
        _selectionConfirmed = false;
        UpdateSelectionVisuals();
        UpdateSelectionInfo();
    }

    private void SelectAll()
    {
        if (_imageNames.Count == 0) return;
        _selectStart = 0;
        _selectEnd = _imageNames.Count - 1;
        _selectionConfirmed = true;
        UpdateSelectionVisuals();
        UpdateSelectionInfo();
    }

    // ======== IMAGE VIEWER ========

    private void OpenViewer(int index)
    {
        if (_mode == "image")
        {
            if (_imageFolderPath == null || _imagePaths.Count == 0) return;
        }
        else
        {
            if (_thumbData == null || _archivePath == null) return;
        }
        _viewerIndex = index;
        _viewerOpen = true;
        _statusBeforeViewer = TxtStatus.Text;
        HeaderBar.Visibility = Visibility.Collapsed;
        HeaderRow.Height = new GridLength(0);
        LeftSidebar.Margin = new Thickness(12, 12 + 56, 12, 12);
        RightSidebar.Padding = new Thickness(0, 56, 0, 0);
        if (_touchMode) ApplyTouchLayout(); // タッチモードではタッチバーを出したままにする
        ViewerBottomBar.Opacity = 0;
        ViewerOverlay.Visibility = Visibility.Visible;
        ApplyImageScaleMode();
        RestoreImageScaleRadio();
        LoadViewerImage(index);
        ViewerSlider.Maximum = _imageNames.Count - 1;
        ViewerSlider.Value = index;
    }

    private void RestoreImageScaleRadio()
    {
        switch (_imageScaleMode)
        {
            case "Fant": RbScaleSmooth.IsChecked = true; break;
            case "HighQuality": RbScaleHQ.IsChecked = true; break;
            case "NearestNeighbor": RbScaleNN.IsChecked = true; break;
            default: RbScaleDefault.IsChecked = true; break;
        }
    }

    private void LoadViewerImage(int index)
    {
        byte[]? data = null;
        string fileName;
        string containerName;

        if (_mode == "image")
        {
            if (_imageFolderPath == null || index < 0 || index >= _imagePaths.Count) return;
            try { data = File.ReadAllBytes(_imagePaths[index]); }
            catch (Exception ex) { SetStatus($"画像読み込みエラー: {ex.Message}"); return; }
            fileName = _imageNames[index];
            containerName = Path.GetFileName(_imageFolderPath);
        }
        else
        {
            if (_archivePath == null) return;
            try
            {
                using var archive = ArchiveFactory.Open(_archivePath);
                data = archive.ReadEntry(_imageNames[index]);
            }
            catch (Exception ex) { SetStatus($"画像読み込みエラー: {ex.Message}"); return; }
            fileName = Path.GetFileName(_imageNames[index]);
            containerName = Path.GetFileName(_archivePath);
        }

        if (data == null) return;

        // GIF animation support
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".gif")
        {
            var stream = new MemoryStream(data);
            var bitmapImage = new BitmapImage();
            bitmapImage.BeginInit();
            bitmapImage.StreamSource = stream;
            bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
            bitmapImage.EndInit();
            bitmapImage.Freeze();
            WpfAnimatedGif.ImageBehavior.SetAnimatedSource(ViewerImage, bitmapImage);
        }
        else
        {
            WpfAnimatedGif.ImageBehavior.SetAnimatedSource(ViewerImage, null);
            ViewerImage.Source = ThumbnailService.LoadFullImage(data);
        }

        ResetViewerZoom(); // 画像が変わったら拡大は解除して全体表示に戻す
        ViewerInfo.Text = $"{containerName} — {fileName} ({index + 1}/{_imageNames.Count})";
        TxtStatus.Text = $"{containerName} — {fileName}";

        if (_mode == "image")
        {
            UpdateFileSize(_imagePaths[index]);
        }
        else
        {
            // Archive viewer: size = uncompressed entry size, dates = archive's dates
            UpdateFileSize(_archivePath);
            TxtFileSize.Text = FormatSize(data.Length);
        }
        TxtFileCounter.Text = $"{index + 1} / {_imageNames.Count}";
    }

    private void ImageScaleMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag)
        {
            _imageScaleMode = tag;
            ApplyImageScaleMode();
            SaveStateOnly();
        }
    }

    private void ApplyImageScaleMode()
    {
        var mode = _imageScaleMode switch
        {
            "Fant" => BitmapScalingMode.Fant,
            "HighQuality" => BitmapScalingMode.HighQuality,
            "NearestNeighbor" => BitmapScalingMode.NearestNeighbor,
            _ => BitmapScalingMode.Unspecified
        };
        RenderOptions.SetBitmapScalingMode(ViewerImage, mode);
    }

    private void CloseViewer()
    {
        _viewerOpen = false;
        ResetViewerZoom();
        WpfAnimatedGif.ImageBehavior.SetAnimatedSource(ViewerImage, null);
        ViewerOverlay.Visibility = Visibility.Collapsed;
        HeaderBar.Visibility = Visibility.Visible;
        HeaderRow.Height = new GridLength(56);
        LeftSidebar.Margin = new Thickness(12);
        RightSidebar.Padding = new Thickness(0);
        if (_touchMode) ApplyTouchLayout(); // 上で戻したヘッダーを、タッチモードではタッチバーに戻す
        TxtStatus.Text = _statusBeforeViewer;
        TxtFileCounter.Text = "";
        if (_mode == "image")
        {
            TxtFileSize.Text = "";
            TxtFileDates.Text = "";
        }
        else
        {
            UpdateFileSize(_archivePath);
        }
    }

    private void ViewerOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_touchMode)
        {
            // タッチモードはタップ位置でページ送り等を行う（ダブルタップの判定もTouchViewer_Up側で行う）
            TouchViewer_Down(e);
            return;
        }

        if (e.ClickCount == 2)
        {
            // 拡大中なら全体表示に戻すだけ。全体表示のときは従来どおり閉じる
            if (_viewerZoom > 1) ResetViewerZoom();
            else CloseViewer();
            return;
        }
        // 拡大中は画像をドラッグして表示位置を動かせる（下部バーの上は除く）
        if (_viewerZoom > 1 && !(ViewerBottomBar.Opacity > 0 && ViewerBottomBar.IsMouseOver))
        {
            _viewerPanning = true;
            _viewerPanLast = e.GetPosition(ViewerOverlay);
            ViewerOverlay.CaptureMouse();
            ViewerOverlay.Cursor = Cursors.SizeAll;
        }
    }

    private void ViewerOverlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_viewerPanning) ViewerOverlay.ReleaseMouseCapture();
        if (_touchMode) TouchViewer_Up(e);
    }

    private void ViewerOverlay_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _viewerPanning = false;
        UpdateViewerCursor();
    }

    private void ViewerOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewerZoom > 1) ClampViewerPan();
    }

    // ======== 閲覧画像の拡大表示 ========
    // Ctrl+ホイール/下部バーのボタンで拡大縮小、ドラッグで移動。拡大中のホイールは上下スクロールで、
    // 上下端まで来たら拡大率を保ったまま前後のページへ移る。

    private const double ViewerZoomStep = 1.25;
    private const double ViewerZoomMax = 16;
    /// <summary>ウィンドウに収まる全体表示を1とした拡大率。</summary>
    private double _viewerZoom = 1;
    private bool _viewerPanning;
    private System.Windows.Point _viewerPanLast;

    /// <summary>Ctrl+ホイール: カーソル位置を中心に拡大縮小する。</summary>
    private void ZoomViewer(int direction, MouseEventArgs e)
        => ZoomViewerAt(direction, e.GetPosition(ViewerImage));

    /// <summary>下部バーのボタン: 閲覧領域の中央を中心に拡大縮小する。</summary>
    private void ZoomViewerAtCenter(int direction)
    {
        var center = new System.Windows.Point(ViewerOverlay.ActualWidth / 2, ViewerOverlay.ActualHeight / 2);
        ZoomViewerAt(direction, ViewerOverlay.TranslatePoint(center, ViewerImage));
    }

    /// <summary>
    /// 画像内の点 p（RenderTransform適用前の画像内座標）が拡大縮小後も同じ画面位置に留まるように拡大率を1段階変える。
    /// </summary>
    private void ZoomViewerAt(int direction, System.Windows.Point p)
    {
        if (ViewerImage.Source == null || ViewerImage.ActualWidth <= 0) return;
        double newZoom = Math.Clamp(direction > 0 ? _viewerZoom * ViewerZoomStep : _viewerZoom / ViewerZoomStep, 1, ViewerZoomMax);
        if (Math.Abs(newZoom - 1) < 0.01) newZoom = 1;
        if (newZoom == _viewerZoom) return;

        ViewerImageTranslate.X += (_viewerZoom - newZoom) * p.X;
        ViewerImageTranslate.Y += (_viewerZoom - newZoom) * p.Y;
        SetViewerZoom(newZoom);
        ClampViewerPan();
    }

    private void SetViewerZoom(double zoom)
    {
        _viewerZoom = zoom;
        ViewerImageScale.ScaleX = ViewerImageScale.ScaleY = zoom;
        ViewerZoomText.Text = $"{zoom * 100:0}%";
        UpdateViewerCursor();
    }

    private void ResetViewerZoom()
    {
        if (_viewerPanning) ViewerOverlay.ReleaseMouseCapture();
        ViewerImageTranslate.X = ViewerImageTranslate.Y = 0;
        SetViewerZoom(1);
    }

    private void BtnViewerZoomIn_Click(object sender, RoutedEventArgs e) => ZoomViewerAtCenter(1);
    private void BtnViewerZoomOut_Click(object sender, RoutedEventArgs e) => ZoomViewerAtCenter(-1);
    private void BtnViewerZoomFit_Click(object sender, RoutedEventArgs e) => ResetViewerZoom();

    /// <summary>
    /// 1枚表示中のホイール。全体表示ならページ送り。拡大中は上下スクロール（Shift併用で左右）し、
    /// 既に上下端までスクロールしていればその方向の前後ページへ拡大率を保ったまま移る。
    /// </summary>
    private void ViewerWheel(MouseWheelEventArgs e)
    {
        int pageDelta = e.Delta > 0 ? -1 : 1;
        if (_viewerZoom <= 1)
        {
            ViewerNavigate(pageDelta);
            return;
        }

        double step = e.Delta * 2;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            ViewerImageTranslate.X += step;
            ClampViewerPan();
            return;
        }

        double before = ViewerImageTranslate.Y;
        ViewerImageTranslate.Y += step;
        ClampViewerPan();
        if (Math.Abs(ViewerImageTranslate.Y - before) < 0.5)
            ViewerNavigate(pageDelta, keepZoom: true);
    }

    /// <summary>
    /// ページ移動後に拡大率と左右位置を引き継ぐ。次のページへ進んだときは上端から、前のページへ戻ったときは下端から表示する。
    /// </summary>
    private void RestoreViewerZoomAfterPageTurn(double zoom, double translateX, bool forward)
    {
        ViewerOverlay.UpdateLayout(); // 新しい画像のサイズで位置を計算するため、先にレイアウトを確定させる
        SetViewerZoom(zoom);
        ViewerImageTranslate.X = translateX;
        ViewerImageTranslate.Y = forward ? double.MaxValue : double.MinValue;
        ClampViewerPan();
    }

    /// <summary>
    /// 拡大した画像が閲覧領域より大きい方向は端に余白が出ない範囲に、小さい方向は中央に寄せる。
    /// </summary>
    private void ClampViewerPan()
    {
        double w = ViewerImage.ActualWidth, h = ViewerImage.ActualHeight;
        double areaW = ViewerOverlay.ActualWidth, areaH = ViewerOverlay.ActualHeight;
        if (w <= 0 || h <= 0) return;
        // 画像は閲覧領域の中央に配置されている（Stretch=Uniform + 既定の中央揃え）
        double ox = (areaW - w) / 2, oy = (areaH - h) / 2;
        ViewerImageTranslate.X = ClampAxis(ViewerImageTranslate.X, w * _viewerZoom, w, ox, areaW);
        ViewerImageTranslate.Y = ClampAxis(ViewerImageTranslate.Y, h * _viewerZoom, h, oy, areaH);

        static double ClampAxis(double t, double scaled, double size, double offset, double area)
            => scaled <= area
                ? (size - scaled) / 2
                : Math.Clamp(t, area - offset - scaled, -offset);
    }

    private void UpdateViewerCursor()
    {
        ViewerOverlay.Cursor = _viewerPanning ? Cursors.SizeAll : _viewerZoom > 1 ? Cursors.Hand : null;
    }

    private DispatcherTimer? _viewerBarHideTimer;

    private void ViewerOverlay_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(ViewerOverlay);
        if (_viewerPanning)
        {
            ViewerImageTranslate.X += pos.X - _viewerPanLast.X;
            ViewerImageTranslate.Y += pos.Y - _viewerPanLast.Y;
            _viewerPanLast = pos;
            ClampViewerPan();
            return;
        }
        if (_touchMode) return; // 下端ホバーで出すバーはPCモード専用（タッチモードは中央タップで切り替える）
        var height = ViewerOverlay.ActualHeight;

        if (height - pos.Y <= 80)
        {
            ShowViewerBar();
        }
        else
        {
            // Start hide timer if not hovering the bar itself
            if (!ViewerBottomBar.IsMouseOver)
                StartViewerBarHideTimer();
        }
    }

    private void ShowViewerBar()
    {
        _viewerBarHideTimer?.Stop();
        ViewerBottomBar.Opacity = 1;
    }

    private void StartViewerBarHideTimer()
    {
        _viewerBarHideTimer?.Stop();
        _viewerBarHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _viewerBarHideTimer.Tick += (_, _) =>
        {
            if (!ViewerBottomBar.IsMouseOver)
                ViewerBottomBar.Opacity = 0;
            _viewerBarHideTimer?.Stop();
        };
        _viewerBarHideTimer.Start();
    }

    private void ViewerBottomBar_MouseEnter(object sender, MouseEventArgs e)
    {
        ShowViewerBar();
    }

    private void ViewerBottomBar_MouseLeave(object sender, MouseEventArgs e)
    {
        // バーから離れたら即座に非表示
        _viewerBarHideTimer?.Stop();
        ViewerBottomBar.Opacity = 0;
    }

    private bool _sliderUpdating;
    private void ViewerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sliderUpdating || !_viewerOpen) return;
        int idx = (int)e.NewValue;
        if (idx != _viewerIndex && idx >= 0 && idx < _imageNames.Count)
        {
            _viewerIndex = idx;
            LoadViewerImage(idx);
        }
    }

    // 閲覧シークバー: 透明領域全体で受け、クリック位置へ即移動＋そのままドラッグ
    private bool _viewerSeekDragging;

    private void ViewerSeekArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewerOpen) return;
        _viewerSeekDragging = true;
        ViewerSeekArea.CaptureMouse();
        ViewerSeekToPoint(e);
        e.Handled = true; // Slider 標準の Thumb/RepeatButton 処理とダブルクリック閉じを抑止
    }

    private void ViewerSeekArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (_viewerSeekDragging)
            ViewerSeekToPoint(e);
    }

    private void ViewerSeekArea_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_viewerSeekDragging) return;
        ViewerSeekArea.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ViewerSeekArea_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _viewerSeekDragging = false;
    }

    private void ViewerSeekToPoint(MouseEventArgs e)
    {
        // Track.ValueFromPoint は「現在の Thumb 位置からの差分」で計算するため、
        // 値変更直後（再レイアウト前）に呼ぶと行き過ぎる。トラック幅から絶対位置で求める。
        if (ViewerSlider.Template?.FindName("PART_Track", ViewerSlider) is not Track track) return;
        double thumbW = track.Thumb?.ActualWidth ?? 0;
        double usable = track.ActualWidth - thumbW;
        if (usable <= 0) return;
        double ratio = Math.Clamp((e.GetPosition(track).X - thumbW / 2) / usable, 0, 1);
        double value = ViewerSlider.Minimum + ratio * (ViewerSlider.Maximum - ViewerSlider.Minimum);
        value = Math.Clamp(Math.Round(value), ViewerSlider.Minimum, ViewerSlider.Maximum);
        if (value != ViewerSlider.Value)
            ViewerSlider.Value = value;
    }

    private void ViewerNavigate(int delta, bool keepZoom = false)
    {
        int newIdx = _viewerIndex + delta;
        if (newIdx >= 0 && newIdx < _imageNames.Count)
        {
            // LoadViewerImageは拡大を解除するので、引き継ぐ場合は先に控えておく
            double zoom = _viewerZoom, translateX = ViewerImageTranslate.X;
            _viewerIndex = newIdx;
            _sliderUpdating = true;
            ViewerSlider.Value = newIdx;
            _sliderUpdating = false;
            LoadViewerImage(newIdx);
            if (keepZoom && zoom > 1)
                RestoreViewerZoomAfterPageTurn(zoom, translateX, delta > 0);
        }
    }

    // ======== FILE NAVIGATION ========

    private string? _lastFolderDir;
    private string? _lastFolderSortMode;

    private void BuildFolderArchives(bool forceReshuffle = false)
    {
        if (_archivePath == null) return;
        var dir = _folderRoot ?? Path.GetDirectoryName(_archivePath);
        if (dir == null) return;

        // Skip rebuild if same folder, same sort mode, and not forced (preserves random order)
        var sortKey = _folderSort + ":" + _folderSortDir;
        if (!forceReshuffle && dir == _lastFolderDir && sortKey == _lastFolderSortMode && _folderArchives.Count > 0)
        {
            _currentArchiveIndex = _folderArchives.FindIndex(f =>
                string.Equals(Path.GetFullPath(f), Path.GetFullPath(_archivePath!), StringComparison.OrdinalIgnoreCase));
            return;
        }

        try
        {
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => Theme.ArchiveExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToList();

            files = SortFiles(files, _folderSort, _folderSortDir);

            _folderArchives = files;
            _lastFolderDir = dir;
            _lastFolderSortMode = sortKey;
            _currentArchiveIndex = _folderArchives.FindIndex(f =>
                string.Equals(Path.GetFullPath(f), Path.GetFullPath(_archivePath!), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            _folderArchives = [];
            _currentArchiveIndex = -1;
        }
    }

    private void UpdateNavigation()
    {
        if (_mode == "image")
        {
            TxtPrevFile.Text = "";
            TxtNextFile.Text = "";
            TxtCurrentFile.Text = _imageFolderPath != null ? Path.GetFileName(_imageFolderPath) : "";
            TxtFilePosition.Text = _imageNames.Count > 0 ? $"({_imageNames.Count}枚)" : "";
            return;
        }

        if (_mode == "tag")
        {
            if (_tagFileList.Count == 0 || _tagFileIndex < 0)
            {
                TxtPrevFile.Text = "";
                TxtCurrentFile.Text = _archivePath != null ? Path.GetFileName(_archivePath) : "";
                TxtFilePosition.Text = "";
                TxtNextFile.Text = "";
                return;
            }

            TxtCurrentFile.Text = Path.GetFileName(_archivePath) ?? "";
            TxtFilePosition.Text = $"({_tagFileIndex + 1}/{_tagFileList.Count})";
            TxtPrevFile.Text = _tagFileIndex > 0 ? Path.GetFileName(_tagFileList[_tagFileIndex - 1]) : "";
            TxtNextFile.Text = _tagFileIndex < _tagFileList.Count - 1
                ? Path.GetFileName(_tagFileList[_tagFileIndex + 1]) : "";
            return;
        }

        if (_mode == "tagvideo")
        {
            if (_tagVideoFileList.Count == 0 || _tagVideoFileIndex < 0)
            {
                TxtPrevFile.Text = "";
                TxtCurrentFile.Text = _videoPath != null ? Path.GetFileName(_videoPath) : "";
                TxtFilePosition.Text = "";
                TxtNextFile.Text = "";
                return;
            }

            TxtCurrentFile.Text = Path.GetFileName(_videoPath) ?? "";
            TxtFilePosition.Text = $"({_tagVideoFileIndex + 1}/{_tagVideoFileList.Count})";
            TxtPrevFile.Text = _tagVideoFileIndex > 0 ? Path.GetFileName(_tagVideoFileList[_tagVideoFileIndex - 1]) : "";
            TxtNextFile.Text = _tagVideoFileIndex < _tagVideoFileList.Count - 1
                ? Path.GetFileName(_tagVideoFileList[_tagVideoFileIndex + 1]) : "";
            return;
        }

        if (_mode == "extract" && _extractFileIndex >= 0)
        {
            TxtCurrentFile.Text = Path.GetFileName(_archivePath) ?? "";
            TxtFilePosition.Text = $"({_extractFileIndex + 1}/{_extractFileList.Count})";
            TxtPrevFile.Text = _extractFileIndex > 0 ? Path.GetFileName(_extractFileList[_extractFileIndex - 1]) : "";
            TxtNextFile.Text = _extractFileIndex < _extractFileList.Count - 1
                ? Path.GetFileName(_extractFileList[_extractFileIndex + 1]) : "";
            return;
        }

        if (_folderArchives.Count == 0 || _currentArchiveIndex < 0)
        {
            TxtPrevFile.Text = "";
            TxtCurrentFile.Text = _archivePath != null ? Path.GetFileName(_archivePath) : "";
            TxtFilePosition.Text = "";
            TxtNextFile.Text = "";
            return;
        }

        TxtCurrentFile.Text = Path.GetFileName(_archivePath) ?? "";
        TxtFilePosition.Text = $"({_currentArchiveIndex + 1}/{_folderArchives.Count})";
        TxtPrevFile.Text = _currentArchiveIndex > 0 ? Path.GetFileName(_folderArchives[_currentArchiveIndex - 1]) : "";
        TxtNextFile.Text = _currentArchiveIndex < _folderArchives.Count - 1
            ? Path.GetFileName(_folderArchives[_currentArchiveIndex + 1]) : "";
    }

    private void NavigateFile(int delta)
    {
        if (_mode == "image")
        {
            if (_cards.Count == 0) { SetStatus("画像フォルダが開かれていません"); return; }
            NavigateImageInGrid(delta);
            return;
        }

        if (_mode == "video")
        {
            if (_videoPath == null) { SetStatus("動画が開かれていません"); return; }
            NavigateVideo(delta);
            return;
        }

        if (_mode == "tag")
        {
            if (_tagFileList.Count == 0) { SetStatus("ファイルが開かれていません"); return; }
            int newTagIdx = _tagFileIndex + delta;
            if (newTagIdx >= 0 && newTagIdx < _tagFileList.Count)
            {
                _tagFileIndex = newTagIdx;
                LoadArchive(_tagFileList[newTagIdx], keepViewer: _viewerOpen);
            }
            return;
        }

        if (_mode == "tagvideo")
        {
            if (_tagVideoFileList.Count == 0) { SetStatus("ファイルが開かれていません"); return; }
            int newTagVideoIdx = _tagVideoFileIndex + delta;
            if (newTagVideoIdx >= 0 && newTagVideoIdx < _tagVideoFileList.Count)
            {
                _tagVideoFileIndex = newTagVideoIdx;
                PlayVideo(_tagVideoFileList[newTagVideoIdx], trackSiblings: false);
            }
            return;
        }

        if (_mode == "extract" && _extractFileIndex >= 0)
        {
            int newExtractIdx = _extractFileIndex + delta;
            if (newExtractIdx >= 0 && newExtractIdx < _extractFileList.Count)
                LoadArchive(_extractFileList[newExtractIdx], keepViewer: _viewerOpen);
            return;
        }

        if (_folderArchives.Count == 0 || _currentArchiveIndex < 0)
        {
            SetStatus("ファイルが開かれていません");
            return;
        }
        int newIdx = _currentArchiveIndex + delta;
        if (newIdx >= 0 && newIdx < _folderArchives.Count)
        {
            LoadArchive(_folderArchives[newIdx], keepViewer: _viewerOpen);
        }
    }

    private void NavigateImageInGrid(int delta)
    {
        if (_cards.Count == 0) return;

        // If viewer is open, navigate in viewer
        if (_viewerOpen)
        {
            ViewerNavigate(delta);
            return;
        }

        int current = _selectStart ?? -1;
        int newIdx = Math.Clamp(current + delta, 0, _cards.Count - 1);
        _selectStart = newIdx;
        _selectEnd = null;
        _selectionConfirmed = false;
        UpdateSelectionVisuals();
        UpdateSelectionInfo();
        _cards[newIdx].BringIntoView();
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e) => NavigateFile(-1);
    private void BtnNext_Click(object sender, RoutedEventArgs e) => NavigateFile(1);
    private void BtnFirst_Click(object sender, RoutedEventArgs e) => JumpToEnd(last: false);
    private void BtnLast_Click(object sender, RoutedEventArgs e) => JumpToEnd(last: true);

    private void JumpToEnd(bool last)
    {
        if (_mode == "image")
        {
            if (_cards.Count == 0) { SetStatus("画像フォルダが開かれていません"); return; }
            int idx = last ? _cards.Count - 1 : 0;
            _selectStart = idx;
            _selectEnd = null;
            _selectionConfirmed = false;
            UpdateSelectionVisuals();
            UpdateSelectionInfo();
            _cards[idx].BringIntoView();
            return;
        }

        if (_mode == "video")
        {
            if (_videoFiles.Count == 0 || _currentVideoIndex < 0) { SetStatus("動画が開かれていません"); return; }
            int idx = last ? _videoFiles.Count - 1 : 0;
            if (idx != _currentVideoIndex) PlayVideo(_videoFiles[idx]);
            return;
        }

        if (_mode == "tag")
        {
            if (_tagFileList.Count == 0) { SetStatus("ファイルが開かれていません"); return; }
            int tagIdx = last ? _tagFileList.Count - 1 : 0;
            if (tagIdx != _tagFileIndex)
            {
                _tagFileIndex = tagIdx;
                LoadArchive(_tagFileList[tagIdx], keepViewer: _viewerOpen);
            }
            return;
        }

        if (_mode == "tagvideo")
        {
            if (_tagVideoFileList.Count == 0) { SetStatus("ファイルが開かれていません"); return; }
            int tagVideoIdx = last ? _tagVideoFileList.Count - 1 : 0;
            if (tagVideoIdx != _tagVideoFileIndex)
            {
                _tagVideoFileIndex = tagVideoIdx;
                PlayVideo(_tagVideoFileList[tagVideoIdx], trackSiblings: false);
            }
            return;
        }

        if (_mode == "extract" && _extractFileIndex >= 0)
        {
            int extractIdx = last ? _extractFileList.Count - 1 : 0;
            if (extractIdx != _extractFileIndex)
                LoadArchive(_extractFileList[extractIdx], keepViewer: _viewerOpen);
            return;
        }

        if (_folderArchives.Count == 0 || _currentArchiveIndex < 0)
        {
            SetStatus("ファイルが開かれていません");
            return;
        }
        int aidx = last ? _folderArchives.Count - 1 : 0;
        if (aidx != _currentArchiveIndex)
            LoadArchive(_folderArchives[aidx], keepViewer: _viewerOpen);
    }

    // ======== SORTING ========

    private void UpdateSortButtons()
    {
        BtnSortName.IsChecked = _folderSort == "name";
        BtnSortDate.IsChecked = _folderSort == "date";
        BtnSortCreated.IsChecked = _folderSort == "created";
        BtnSortSize.IsChecked = _folderSort == "size";
        BtnSortRandom.IsChecked = _folderSort == "random";

        string arrow = _folderSortDir == "asc" ? " ▲" : " ▼";
        BtnSortName.Content = "名前順" + (_folderSort == "name" ? arrow : "");
        BtnSortDate.Content = "更新日順" + (_folderSort == "date" ? arrow : "");
        BtnSortCreated.Content = "作成日順" + (_folderSort == "created" ? arrow : "");
        BtnSortSize.Content = "サイズ順" + (_folderSort == "size" ? arrow : "");
    }

    private void SelectSort(string mode)
    {
        bool sameType = _folderSort == mode;
        if (mode == "random")
        {
            _folderSort = "random";
            UpdateSortButtons();
            RebuildFileListForSort(forceReshuffle: true);
            return;
        }

        if (sameType)
        {
            _folderSortDir = _folderSortDir == "asc" ? "desc" : "asc";
        }
        else
        {
            _folderSort = mode;
            _folderSortDir = mode == "name" ? "asc" : "desc";
        }
        UpdateSortButtons();
        RebuildFileListForSort();
    }

    private void BtnSortName_Click(object sender, RoutedEventArgs e) => SelectSort("name");
    private void BtnSortDate_Click(object sender, RoutedEventArgs e) => SelectSort("date");
    private void BtnSortCreated_Click(object sender, RoutedEventArgs e) => SelectSort("created");
    private void BtnSortSize_Click(object sender, RoutedEventArgs e) => SelectSort("size");
    private void BtnSortRandom_Click(object sender, RoutedEventArgs e) => SelectSort("random");

    private static List<string> SortFiles(List<string> files, string mode, string dir, bool byFileName = false)
    {
        switch (mode)
        {
            case "name":
                if (byFileName)
                    files.Sort((a, b) => NaturalStringComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
                else
                    files.Sort(NaturalStringComparer.Instance);
                if (dir == "desc") files.Reverse();
                return files;
            case "date":
                return dir == "asc"
                    ? files.OrderBy(f => SafeLastWrite(f)).ToList()
                    : files.OrderByDescending(f => SafeLastWrite(f)).ToList();
            case "created":
                return dir == "asc"
                    ? files.OrderBy(f => SafeCreation(f)).ToList()
                    : files.OrderByDescending(f => SafeCreation(f)).ToList();
            case "size":
                return dir == "asc"
                    ? files.OrderBy(f => SafeSize(f)).ToList()
                    : files.OrderByDescending(f => SafeSize(f)).ToList();
            case "random":
                var rnd = new Random();
                return files.OrderBy(_ => rnd.Next()).ToList();
        }
        return files;
    }

    private static DateTime SafeLastWrite(string path)
    {
        try { return File.GetLastWriteTime(path); } catch { return DateTime.MinValue; }
    }

    private static DateTime SafeCreation(string path)
    {
        try { return File.GetCreationTime(path); } catch { return DateTime.MinValue; }
    }

    private static long SafeSize(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private void RebuildFileListForSort(bool forceReshuffle = false)
    {
        if (_mode == "image")
        {
            if (_imageFolderPath != null) LoadImageFolder(_imageFolderPath);
        }
        else if (_mode == "video")
        {
            if (_videoPath != null)
            {
                BuildVideoFileList(forceReshuffle);
                if (forceReshuffle && _videoFiles.Count > 0)
                    PlayVideo(_videoFiles[0]);
                else
                    UpdateVideoNavigation();
            }
        }
        else if (_mode == "tag")
        {
            if (_tagFileList.Count > 0)
                RebuildTagFileListForSort();
        }
        else if (_mode == "tagvideo")
        {
            if (_tagVideoFileList.Count > 0)
                RebuildTagVideoFileListForSort();
        }
        else if (_mode == "extract" && _extractFileIndex >= 0)
        {
            // 検索結果の並びで移動している間は、タグ閲覧と同じく並べ替えるだけで何も開き直さない
            RebuildExtractFileListForSort();
        }
        else
        {
            if (_mode == "extract" && _extractFileList.Count > 0)
                RebuildExtractFileListForSort();
            if (_archivePath != null)
            {
                BuildFolderArchives(forceReshuffle);
                if (forceReshuffle && _folderArchives.Count > 0)
                    LoadArchive(_folderArchives[0]);
                else
                    UpdateNavigation();
            }
        }
    }

    // ======== CARD ORIENTATION ========

    private void UpdateOrientButtons()
    {
        BtnPortrait.IsChecked = _cardOrient == "portrait";
        BtnLandscape.IsChecked = _cardOrient == "landscape";
    }

    private void BtnPortrait_Click(object sender, RoutedEventArgs e)
    {
        _cardOrient = "portrait";
        UpdateOrientButtons();
        ResizeThumbnails();
    }

    private void BtnLandscape_Click(object sender, RoutedEventArgs e)
    {
        _cardOrient = "landscape";
        UpdateOrientButtons();
        ResizeThumbnails();
    }

    // ======== ZOOM ========

    private void ZoomThumbnails(int delta)
    {
        int newSize = _thumbSize + delta * Theme.ThumbSizeStep;
        newSize = Math.Clamp(newSize, Theme.ThumbSizeMin, Theme.ThumbSizeMax);
        if (newSize == _thumbSize) return;
        _thumbSize = newSize;
        ResizeThumbnails();
    }

    /// <summary>
    /// サムネサイズ/向きの変更を反映する。カードの作り直しもビットマップのデコードも行わず
    /// 表示サイズだけを更新して即座に追従させ、実解像度での作り直しは操作が止まってから
    /// バックグラウンドで行う（ホイールを回すたびに全画像を再デコードしないため）。
    /// </summary>
    private void ResizeThumbnails()
    {
        if (_thumbData == null) return;

        // 表示倍率が変わると内容の総高さも変わるので、位置は比率で保つ
        double ratio = GridScroller.ScrollableHeight > 0
            ? GridScroller.VerticalOffset / GridScroller.ScrollableHeight
            : 0;

        int thumbW = _cardOrient == "portrait" ? _thumbSize * 2 / 3 : _thumbSize;
        int cardW = thumbW + 32;
        foreach (var card in _cards)
        {
            card.Width = cardW;
            card.ApplyThumbSize(_thumbSize, _cardOrient);
        }

        GridScroller.UpdateLayout();
        GridScroller.ScrollToVerticalOffset(ratio * GridScroller.ScrollableHeight);

        ScheduleThumbnailRedecode();
    }

    private void ScheduleThumbnailRedecode()
    {
        if (_redecodeTimer == null)
        {
            _redecodeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _redecodeTimer.Tick += (_, _) =>
            {
                _redecodeTimer!.Stop();
                _ = RedecodeThumbnailsAsync();
            };
        }
        _redecodeTimer.Stop();
        _redecodeTimer.Start();
    }

    /// <summary>現在の表示サイズちょうどにサムネイルを作り直す（ぼけの解消）。</summary>
    private async Task RedecodeThumbnailsAsync()
    {
        if (_thumbData == null) return;

        _redecodeCts?.Cancel();
        _redecodeCts = new CancellationTokenSource();
        var ct = _redecodeCts.Token;

        var data = _thumbData;
        int size = _thumbSize;
        string orient = _cardOrient;
        var bitmaps = new BitmapSource?[data.Length];
        var sizes = new (int W, int H)[data.Length];

        try
        {
            await Task.Run(() =>
            {
                Parallel.For(0, data.Length,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                        CancellationToken = ct
                    },
                    i =>
                    {
                        if (data[i] == null) return;
                        bitmaps[i] = ThumbnailService.CreateDisplayThumbnail(data[i]!, size, orient, out int w, out int h);
                        sizes[i] = (w, h);
                    });
            }, ct);
        }
        catch (OperationCanceledException) { return; }
        catch { return; }

        // 作り直している間に条件が変わっていたら破棄する（次のタイマーが改めて走る）
        if (ct.IsCancellationRequested || !ReferenceEquals(_thumbData, data)
            || _thumbSize != size || _cardOrient != orient) return;

        _thumbnails = bitmaps;
        _thumbSrcSizes = sizes;
        for (int i = 0; i < _cards.Count && i < bitmaps.Length; i++)
        {
            if (bitmaps[i] != null) _cards[i].UpdateThumbnail(bitmaps[i]);
        }
    }

    // ======== ACTIONS ========

    private async void ExecuteImageAction(ActionItem action)
    {
        if (_imageFolderPath == null || !_selectStart.HasValue || string.IsNullOrEmpty(action.Folder))
        {
            if (_imageFolderPath == null || !_selectStart.HasValue) SetStatus("画像が選択されていません");
            return;
        }
        int idx = _viewerOpen ? _viewerIndex : _selectStart.Value;
        if (idx < 0 || idx >= _imagePaths.Count) return;

        var src = _imagePaths[idx];
        var dst = Path.Combine(action.Folder, Path.GetFileName(src));

        try
        {
            Directory.CreateDirectory(action.Folder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            var verb = action.Copy ? "コピー" : "移動";
            var msg = $"{verb}中: {Path.GetFileName(src)}...";
            if (action.Copy)
                await CopyFileWithProgress(src, dst, msg);
            else
                await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            if (!action.Copy) RecordUndo(src, dst, "image");
            SetStatus($"{verb}しました: {Path.GetFileName(dst)}");
            if (!action.Copy) AfterImageAction(idx);
        }
        catch (Exception ex)
        {
            ShowError($"ファイル操作に失敗しました:\n{ex.Message}");
        }
    }

    private void AfterImageAction(int removedIndex)
    {
        _imageNames.RemoveAt(removedIndex);
        _imagePaths.RemoveAt(removedIndex);

        // Shrink _thumbData array
        if (_thumbData != null && removedIndex < _thumbData.Length)
        {
            var newData = new byte[]?[_thumbData.Length - 1];
            for (int i = 0, j = 0; i < _thumbData.Length; i++)
            {
                if (i == removedIndex) continue;
                newData[j++] = _thumbData[i];
            }
            _thumbData = newData;
        }

        if (_imageNames.Count == 0)
        {
            _imageFolderPath = null;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            _thumbData = null;
            _thumbnails = null;
            _thumbSrcSizes = null;
            EmptyMessage.Visibility = Visibility.Visible;
            var tb = EmptyMessage.Children.OfType<TextBlock>().LastOrDefault();
            if (tb != null) tb.Text = "画像フォルダを「開く」で選択またはドロップ";
            _selectStart = null;
            if (_viewerOpen) CloseViewer();
            UpdateNavigation();
            RebuildSidebar();
            return;
        }

        BuildThumbnails();
        RebuildGrid();

        int newIdx = Math.Clamp(removedIndex, 0, _imageNames.Count - 1);
        _selectStart = newIdx;
        _selectEnd = null;
        UpdateSelectionVisuals();
        UpdateSelectionInfo();
        _cards[newIdx].BringIntoView();

        UpdateNavigation();
        SetStatus($"{Path.GetFileName(_imageFolderPath)} — {_imageNames.Count}枚");
        RebuildSidebar();

        // If viewer is open, show next image
        if (_viewerOpen)
        {
            _viewerIndex = newIdx;
            ViewerSlider.Maximum = _imageNames.Count - 1;
            _sliderUpdating = true;
            ViewerSlider.Value = newIdx;
            _sliderUpdating = false;
            LoadViewerImage(newIdx);
        }
    }

    private async void ExecuteAction(ActionItem action)
    {
        if (_archivePath == null || string.IsNullOrEmpty(action.Folder))
        {
            if (_archivePath == null) SetStatus("ファイルが開かれていません");
            return;
        }

        // アクション後は抽出リストをクリアするので、抽出し忘れた範囲指定が消えないよう確認する
        if (_mode == "extract")
        {
            int pending = _extractEntries.Count(entry => !entry.Extracted);
            if (pending > 0)
            {
                var verbForConfirm = action.Copy ? "コピー" : "移動";
                if (new Dialogs.ConfirmDialog(
                        $"抽出リストに未抽出の項目が{pending}件あります。\nこのまま{verbForConfirm}すると抽出リストはクリアされます。続けますか？")
                    { Owner = this }.ShowDialog() != true)
                    return;
            }
        }

        if (!action.Copy && _mode == "extract" && _archivePath == _extractFromTagPath)
        {
            SetStatus("タグ閲覧から開いたファイルは移動できません");
            return;
        }

        var src = _archivePath;
        var dst = Path.Combine(action.Folder, Path.GetFileName(src));

        try
        {
            Directory.CreateDirectory(action.Folder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            if (!action.Copy) await ReleaseArchiveLoadAsync(); // 展開中のアーカイブを開いたままだと移動に失敗するため

            var verb = action.Copy ? "コピー" : "移動";
            var msg = $"{verb}中: {Path.GetFileName(src)}...";
            if (action.Copy)
                await CopyFileWithProgress(src, dst, msg);
            else
                await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            if (!action.Copy) RecordUndo(src, dst, _mode);
            SetStatus($"{verb}しました: {Path.GetFileName(dst)}");
            // 抽出リストは評価したアーカイブの範囲指定なので、評価を終えたら持ち越さない
            if (_mode == "extract" && _extractEntries.Count > 0)
            {
                _extractEntries.Clear();
                RebuildExtractList();
            }
            if (!action.Copy) AfterFileAction();
        }
        catch (Exception ex)
        {
            ShowError($"ファイル操作に失敗しました:\n{ex.Message}");
        }
    }

    private async void ExecuteVideoAction(ActionItem action)
    {
        if (_videoPath == null || string.IsNullOrEmpty(action.Folder))
        {
            if (_videoPath == null) SetStatus("動画が開かれていません");
            return;
        }

        var src = _videoPath;
        var dst = Path.Combine(action.Folder, Path.GetFileName(src));

        try
        {
            Directory.CreateDirectory(action.Folder);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            StopVideo();

            var verb = action.Copy ? "コピー" : "移動";
            var msg = $"{verb}中: {Path.GetFileName(src)}...";
            if (action.Copy)
                await CopyFileWithProgress(src, dst, msg);
            else
                await MoveFileWithProgress(src, dst, msg);
            File.SetLastWriteTime(dst, DateTime.Now);

            if (!action.Copy) RecordUndo(src, dst, "video");
            SetStatus($"{verb}しました: {Path.GetFileName(dst)}");
            if (!action.Copy) AfterVideoAction();
        }
        catch (Exception ex)
        {
            ShowError($"ファイル操作に失敗しました:\n{ex.Message}");
        }
    }

    /// <summary>
    /// ファイルをコピー（進捗付き）。500ms以上かかる場合はプログレスダイアログを表示。
    /// </summary>
    private async Task CopyFileWithProgress(string src, string dst, string message)
    {
        var srcInfo = new FileInfo(src);
        long totalBytes = srcInfo.Length;

        ProgressDialog? dlg = null;
        var showTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        showTimer.Tick += (_, _) =>
        {
            showTimer.Stop();
            dlg = new ProgressDialog(message) { Owner = this };
            dlg.Show();
        };
        showTimer.Start();

        try
        {
            await Task.Run(() =>
            {
                using var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read);
                using var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write);
                var buffer = new byte[1024 * 1024]; // 1MB buffer
                long copied = 0;
                int read;
                while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dstStream.Write(buffer, 0, read);
                    copied += read;
                    if (totalBytes > 0)
                    {
                        var pct = (double)copied / totalBytes * 100;
                        var copiedMB = copied / (1024.0 * 1024.0);
                        var totalMB = totalBytes / (1024.0 * 1024.0);
                        Dispatcher.BeginInvoke(() =>
                            dlg?.UpdateProgress(pct, $"{copiedMB:F1} MB / {totalMB:F1} MB ({pct:F0}%)"));
                    }
                }
            });
        }
        finally
        {
            showTimer.Stop();
            dlg?.Close();
        }
    }

    /// <summary>
    /// ファイルを移動（同ドライブならrename、異ドライブならコピー+削除で進捗表示）。
    /// </summary>
    private async Task MoveFileWithProgress(string src, string dst, string message)
    {
        // 同じドライブならrenameで一瞬
        if (Path.GetPathRoot(Path.GetFullPath(src))?.Equals(
                Path.GetPathRoot(Path.GetFullPath(dst)), StringComparison.OrdinalIgnoreCase) == true)
        {
            await Task.Run(() =>
            {
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(src, dst);
            });
        }
        else
        {
            // 異なるドライブ → コピー+削除
            if (File.Exists(dst)) File.Delete(dst);
            await CopyFileWithProgress(src, dst, message);
            File.Delete(src);
        }
    }

    private string ResolveConflict(string src, string dst)
    {
        var srcSize = new FileInfo(src).Length;
        var dstSize = new FileInfo(dst).Length;
        string sizeCompare = srcSize > dstSize ? "移動元が大きい" :
                             srcSize < dstSize ? "移動先が大きい" : "同じサイズ";

        var dlg = new ConflictDialog(Path.GetFileName(dst),
            FormatSize(srcSize), FormatSize(dstSize), sizeCompare);
        dlg.Owner = this;
        dlg.ShowDialog();
        return dlg.Result; // "overwrite", "rename", "skip"
    }

    private static string MakeUniquePath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int n = 1;
        string result;
        do
        {
            n++;
            result = Path.Combine(dir, $"{stem} ({n}){ext}");
        } while (File.Exists(result));
        return result;
    }

    private void AfterFileAction()
    {
        if (_mode == "extract" && _extractFileIndex >= 0)
        {
            AfterExtractFileRemovedFromList();
            return;
        }

        int oldIdx = _currentArchiveIndex;

        // Remove the moved file from the cached list
        if (oldIdx >= 0 && oldIdx < _folderArchives.Count)
            _folderArchives.RemoveAt(oldIdx);

        // 次のファイルを開くかの設定はチェックボックスを置いている抽出モードだけに効かせる
        if (_folderArchives.Count == 0 || (_mode == "extract" && !_openNextAfterRemove))
        {
            if (_viewerOpen) CloseViewer();
            _archivePath = null;
            _currentArchiveIndex = -1;
            LoadCancelledPanel.Visibility = Visibility.Collapsed;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            EmptyMessage.Visibility = Visibility.Visible;
            UpdateNavigation();
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        int idx = Math.Clamp(oldIdx, 0, _folderArchives.Count - 1);
        _archivePath = _folderArchives[idx];
        _currentArchiveIndex = idx;
        CloseViewer();
        LoadArchive(_folderArchives[idx], keepViewer: false);
    }

    private void AfterVideoAction()
    {
        int oldIdx = _currentVideoIndex;

        // Remove the moved file from the cached list (don't rebuild from disk,
        // because _videoPath now points to the moved destination)
        if (oldIdx >= 0 && oldIdx < _videoFiles.Count)
            _videoFiles.RemoveAt(oldIdx);

        if (_videoFiles.Count == 0)
        {
            _videoPath = null;
            _lastVideoDirCache = null;
            VideoOverlay.Visibility = Visibility.Collapsed;
            EmptyMessage.Visibility = Visibility.Visible;
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        int idx = Math.Clamp(oldIdx, 0, _videoFiles.Count - 1);
        _videoPath = _videoFiles[idx];
        _currentVideoIndex = idx;
        PlayVideo(_videoFiles[idx]);
    }

    // ======== EXTRACT ========

    private void BtnExtractRange_Click(object sender, RoutedEventArgs e)
    {
        if (_selectStart == null || _archivePath == null) return;

        int s = _selectStart.Value;
        int end = _selectEnd ?? s;
        if (s > end) (s, end) = (end, s);

        var dlg = new NameInputDialog(Path.GetFileNameWithoutExtension(_archivePath));
        dlg.Owner = this;
        if (dlg.ShowDialog() != true) return;

        var saveDialog = new SaveFileDialog
        {
            Filter = "ZIP|*.zip",
            FileName = dlg.GeneratedFileName
        };
        if (saveDialog.ShowDialog() != true) return;

        try
        {
            using var archive = ArchiveFactory.Open(_archivePath);
            ExtractRangeToZip(archive, _imageNames, s, end, saveDialog.FileName);
            SetStatus($"抽出完了: {Path.GetFileName(saveDialog.FileName)}");
        }
        catch (Exception ex)
        {
            ShowError($"抽出に失敗しました:\n{ex.Message}");
        }
    }

    /// <param name="onImageWritten">1枚書き込むごとに呼ばれる（進捗表示用）。</param>
    private static void ExtractRangeToZip(IArchiveReader archive, IReadOnlyList<string> imageNames,
        int start, int end, string outputPath, Action? onImageWritten = null)
    {
        try
        {
            using var zip = new ZipArchive(File.Create(outputPath), ZipArchiveMode.Create);
            for (int i = start; i <= end; i++)
            {
                var data = archive.ReadEntry(imageNames[i]);
                var entryName = Path.GetFileName(imageNames[i]);
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                    entryStream.Write(data);
                onImageWritten?.Invoke();
            }
        }
        catch
        {
            // 書きかけの壊れたZIPを残さない
            try { File.Delete(outputPath); } catch { }
            throw;
        }
    }

    // Extract mode - right sidebar
    private void BtnAddToExtractList_Click(object sender, RoutedEventArgs e)
    {
        if (_selectStart == null) return;
        int s = _selectStart.Value;
        int end = _selectEnd ?? s;
        if (s > end) (s, end) = (end, s);

        _extractEntries.Add(new ExtractEntry { Start = s, End = end });
        RebuildExtractList();
        RightSidebarScroller.ScrollToEnd();
        BtnClearSelection_Click(sender, e);
    }

    private void BtnClearExtractList_Click(object sender, RoutedEventArgs e)
    {
        if (_extractEntries.Count == 0) return;
        var result = MessageBox.Show(
            $"抽出リスト（{_extractEntries.Count}件）をすべてクリアしますか？",
            "確認", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;
        _extractEntries.Clear();
        RebuildExtractList();
        SetStatus("抽出リストをクリアしました");
    }

    private async void BtnExecuteExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_extractEntries.Count == 0 || _archivePath == null) return;
        if (string.IsNullOrEmpty(_extractOutputFolder))
        {
            MessageBox.Show("抽出先フォルダを設定してください", "エラー");
            return;
        }

        // 実行中にリストや開いているアーカイブが変わっても影響しないよう、対象をここで確定しておく
        var archivePath = _archivePath;
        var outputFolder = _extractOutputFolder;
        var imageNames = _imageNames.ToList();
        var jobs = _extractEntries.Select((entry, listIndex) => (Entry: entry, ListIndex: listIndex))
            .Where(j => !j.Entry.Extracted).ToList();
        if (jobs.Count == 0) return;
        int totalImages = jobs.Sum(j => j.Entry.End - j.Entry.Start + 1);

        var dlg = new ProgressDialog("抽出中...") { Owner = this };
        dlg.UpdateProgress(0, $"0 / {jobs.Count}件");
        // 抽出中にメイン画面を操作されないよう、ダイアログを閉じるまで無効化する
        IsEnabled = false;
        dlg.Show();

        var completed = new List<ExtractEntry>();
        Exception? error = null;
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(outputFolder);
                using var archive = ArchiveFactory.Open(archivePath);
                int imagesDone = 0;
                for (int k = 0; k < jobs.Count; k++)
                {
                    var (entry, listIndex) = jobs[k];
                    var outputPath = Path.Combine(outputFolder, BuildExtractFileName(entry, listIndex, archivePath));

                    // Unique filename
                    if (File.Exists(outputPath))
                    {
                        var stem = Path.GetFileNameWithoutExtension(outputPath);
                        int n = 2;
                        while (File.Exists(outputPath))
                        {
                            outputPath = Path.Combine(outputFolder, $"{stem}_{n}.zip");
                            n++;
                        }
                    }

                    var jobLabel = $"{k + 1} / {jobs.Count}件";
                    var outputName = Path.GetFileName(outputPath);
                    Dispatcher.BeginInvoke(() => dlg.SetMessage($"抽出中: {outputName}"));
                    ExtractRangeToZip(archive, imageNames, entry.Start, entry.End, outputPath, () =>
                    {
                        imagesDone++;
                        var pct = (double)imagesDone / totalImages * 100;
                        var text = $"{jobLabel}  {imagesDone} / {totalImages}枚 ({pct:F0}%)";
                        Dispatcher.BeginInvoke(() => dlg.UpdateProgress(pct, text));
                    });
                    completed.Add(entry);
                }
            });
        }
        catch (Exception ex)
        {
            error = ex;
        }

        dlg.Close();
        IsEnabled = true;
        // 失敗しても書き終わった分は抽出済みにする
        foreach (var entry in completed) entry.Extracted = true;
        RebuildExtractList();

        if (error != null)
            ShowError($"抽出に失敗しました（{completed.Count}件は完了）:\n{error.Message}");
        else
            SetStatus($"{completed.Count}件の抽出が完了しました");
    }

    /// <summary>
    /// 抽出ZIPのファイル名。著者・作品・話がすべて空欄なら「元ファイル名_リスト上の位置(2桁)」、
    /// どれか入力があれば「著者_作品_話_元ファイル名」（空欄は省く）。
    /// </summary>
    private static string BuildExtractFileName(ExtractEntry entry, int listIndex, string? archivePath)
    {
        var archiveStem = archivePath != null ? Path.GetFileNameWithoutExtension(archivePath) : "";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(entry.Author)) parts.Add(entry.Author);
        if (!string.IsNullOrEmpty(entry.Title)) parts.Add(entry.Title);
        if (!string.IsNullOrEmpty(entry.Episode)) parts.Add(entry.Episode);

        if (parts.Count == 0)
            return $"{archiveStem}_{listIndex + 1:00}.zip";

        if (archivePath != null) parts.Add(archiveStem);
        return string.Join("_", parts) + ".zip";
    }

    private void RebuildExtractList()
    {
        ExtractListPanel.Children.Clear();
        BtnClearExtractList.IsEnabled = _extractEntries.Count > 0;
        // 検索タブを見ている間もリストに中身があることが分かるよう、タブに件数を出す
        BtnExtractTabList.Content = _extractEntries.Count > 0 ? $"抽出リスト（{_extractEntries.Count}）" : "抽出リスト";
        for (int i = 0; i < _extractEntries.Count; i++)
        {
            var entry = _extractEntries[i];
            var idx = i;

            var border = new Border
            {
                Background = entry.Extracted ? new SolidColorBrush(Color.FromArgb(30, 34, 197, 94)) : Theme.PanelBrush,
                BorderBrush = Theme.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 4)
            };

            var panel = new StackPanel();

            // Header row
            var headerRow = new DockPanel();
            headerRow.Children.Add(new TextBlock
            {
                Text = $"#{entry.Start + 1}〜#{entry.End + 1} ({entry.End - entry.Start + 1}枚)",
                Foreground = Theme.TextBrush,
                FontSize = 13,
                FontWeight = FontWeights.Bold
            });
            var removeBtn = CreateSidebarButton("×", () =>
            {
                _extractEntries.RemoveAt(idx);
                RebuildExtractList();
            });
            DockPanel.SetDock(removeBtn, Dock.Right);
            headerRow.Children.Insert(0, removeBtn);
            panel.Children.Add(headerRow);

            // Metadata fields
            AddExtractField(panel, "著者", entry.Author, v => entry.Author = v);
            AddExtractField(panel, "作品", entry.Title, v => entry.Title = v);
            AddExtractField(panel, "話", entry.Episode, v => entry.Episode = v);

            // Preview
            var preview = BuildExtractFileName(entry, idx, _archivePath);
            panel.Children.Add(new TextBlock
            {
                Text = $"→ {preview}",
                Foreground = Theme.SubtextBrush,
                FontSize = 9,
                Margin = new Thickness(0, 2, 0, 0)
            });

            border.Child = panel;
            ExtractListPanel.Children.Add(border);
        }
    }

    private void AddExtractField(StackPanel panel, string label, string value, Action<string> onChange)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = Theme.SubtextBrush,
            FontSize = 14,
            Width = 30,
            VerticalAlignment = VerticalAlignment.Center
        });
        var tb = new TextBox
        {
            Text = value,
            Width = 180,
            Background = Theme.BgBrush,
            Foreground = Theme.TextBrush,
            BorderBrush = Theme.BorderBrush,
            CaretBrush = Theme.TextBrush,
            FontSize = 13,
            Padding = new Thickness(4, 2, 4, 2)
        };
        tb.TextChanged += (_, _) => onChange(tb.Text);
        row.Children.Add(tb);
        panel.Children.Add(row);
    }

    // ======== EXTRACT FILE SEARCH ========
    // タグ閲覧の検索と同じ動き（検索は一覧を作るだけ・ダブルクリックで開く・並べ替え追従）。タグ・作品名は扱わずファイル名だけで絞り込む。

    private CancellationTokenSource? _extractListCts;
    // _extractFileList の参照が変わっていなければ、パネルは既にそのリストの内容を反映している
    private List<string>? _extractFileListPanelBuiltFor;
    // 再描画中に選択を復元する間は、選択変更イベントでヘッダーを書き換えない
    private bool _suppressExtractFileListSelection;

    private sealed record ExtractFileListItem(string Path, Func<string?> GetCurrentPath)
    {
        public string FileName => System.IO.Path.GetFileName(Path);

        public Visibility IsCurrentlyOpenVisibility =>
            string.Equals(Path, GetCurrentPath(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

        public string FileSizeText
        {
            get
            {
                var identity = GetFileIdentity(Path);
                return identity == null ? "" : FormatSize(identity.Value.Size);
            }
        }
    }

    private void BtnExtractTab_Click(object sender, RoutedEventArgs e)
    {
        bool search = sender == BtnExtractTabSearch;
        BtnExtractTabList.IsChecked = !search;
        BtnExtractTabSearch.IsChecked = search;
        ExtractListTabContent.Visibility = search ? Visibility.Collapsed : Visibility.Visible;
        ExtractSearchTabContent.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TxtExtractSearchText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ExecuteExtractSearch();
    }

    private void BtnExecuteExtractSearch_Click(object sender, RoutedEventArgs e) => ExecuteExtractSearch();

    private void TxtExtractSearchText_LostFocus(object sender, RoutedEventArgs e) => SaveStateOnly();

    private void BtnClearExtractSearchText_Click(object sender, RoutedEventArgs e)
    {
        TxtExtractSearchText.Clear();
        SaveStateOnly();
    }

    /// <summary>検索実行は一覧を更新するだけで、開いているファイルは閉じない・新たに何かを開くこともしない。</summary>
    private async void ExecuteExtractSearch()
    {
        if (_extractSourceFolders.Count == 0)
        {
            SetStatus("ソースフォルダが設定されていません（⚙ プリセット設定で追加してください）");
            return;
        }

        SetStatus("検索しています...");
        var results = await RebuildExtractFileListAsync("検索中...");
        if (results == null) return;
        SetStatus(results.Count > 0 ? $"検索結果: {results.Count:N0}件" : "検索結果が見つかりません");
    }

    /// <summary>ソート条件変更（ランダム含む）時、検索条件を保ったまま並べ直す。開いているファイルは閉じない・新たに開かない。</summary>
    private async void RebuildExtractFileListForSort() => await RebuildExtractFileListAsync("並べ替え中...");

    /// <summary>検索を実行して_extractFileListを差し替える。キャンセル・失敗時はnullを返し、一覧はそのまま残す。</summary>
    private async Task<List<string>?> RebuildExtractFileListAsync(string progressText)
    {
        _extractListCts?.Cancel();
        _extractListCts = new CancellationTokenSource();
        var ct = _extractListCts.Token;

        TxtExtractFileListHeader.Text = progressText;

        List<string> results;
        try
        {
            results = await ComputeExtractSearchResultsAsync(ct);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            SetStatus($"エラー: {ex.Message}");
            UpdateExtractFileListHeaderText();
            return null;
        }
        if (ct.IsCancellationRequested) return null;

        _extractFileList = results;
        _extractFileIndex = _mode == "extract" && _archivePath != null ? IndexOfExtractFile(_archivePath) : -1;
        UpdateNavigation();
        RebuildExtractFileListPanel();
        return results;
    }

    /// <summary>
    /// プリセットのソースフォルダ（サブフォルダ含む）から、ファイル名（拡張子除く）に検索文字列を含むアーカイブを集めて並べ替える。
    /// 検索文字列が空なら全件。走査はバックグラウンドで行い、UIをブロックしない。
    /// </summary>
    private async Task<List<string>> ComputeExtractSearchResultsAsync(CancellationToken ct)
    {
        var folders = DedupeNestedFolders(_extractSourceFolders);
        var keywords = SplitSearchKeywords(TxtExtractSearchText.Text.Trim());
        var sort = _folderSort;
        var sortDir = _folderSortDir;

        return await Task.Run(() =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            var list = new List<TagFileEntry>();
            int scanned = 0;

            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(folder)) continue;

                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                {
                    if (++scanned % 1000 == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        var s = scanned; var m = list.Count;
                        Dispatcher.BeginInvoke(() => TxtExtractFileListHeader.Text = $"走査中... {s:N0}件 / {m:N0}件該当");
                    }

                    if (!Theme.ArchiveExtensions.Contains(file.Extension.ToLowerInvariant())) continue;
                    if (keywords.Length > 0 &&
                        !MatchesAllKeywords(keywords, Path.GetFileNameWithoutExtension(file.Name), null)) continue;
                    list.Add(new TagFileEntry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTime));
                }
            }

            ct.ThrowIfCancellationRequested();
            return SortFileEntries(list, sort, sortDir).Select(e => e.Path).ToList();
        }, ct);
    }

    private static List<TagFileEntry> SortFileEntries(List<TagFileEntry> list, string sort, string sortDir)
    {
        switch (sort)
        {
            case "name":
                list = [.. list.OrderBy(e => Path.GetFileName(e.Path), NaturalStringComparer.Instance)];
                if (sortDir == "desc") list.Reverse();
                return list;
            case "date":
                return sortDir == "asc" ? [.. list.OrderBy(e => e.Ticks)] : [.. list.OrderByDescending(e => e.Ticks)];
            case "created":
                return sortDir == "asc" ? [.. list.OrderBy(e => e.Created)] : [.. list.OrderByDescending(e => e.Created)];
            case "size":
                return sortDir == "asc" ? [.. list.OrderBy(e => e.Size)] : [.. list.OrderByDescending(e => e.Size)];
            case "random":
                var rnd = new Random();
                return [.. list.OrderBy(_ => rnd.Next())];
            default:
                return list;
        }
    }

    private int IndexOfExtractFile(string path) =>
        _extractFileList.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 右サイドバーに_extractFileListを表示する。ListBoxのUI仮想化に任せるので数万件でも全件そのまま渡せる。
    /// forceRefreshContent: 並び順は変わらないが「今開いているファイル」の印だけ更新したい場合にtrueを指定する。
    /// </summary>
    private void RebuildExtractFileListPanel(bool forceRefreshContent = false)
    {
        if (forceRefreshContent || !ReferenceEquals(_extractFileListPanelBuiltFor, _extractFileList))
        {
            // 印の更新だけなら複数選択をそのまま残す
            var selectedPaths = forceRefreshContent
                ? ExtractFileListPanel.SelectedItems.Cast<ExtractFileListItem>().Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            _suppressExtractFileListSelection = true;
            var items = _extractFileList.Select(p => new ExtractFileListItem(p, () => _archivePath)).ToList();
            ExtractFileListPanel.ItemsSource = items;
            if (selectedPaths is { Count: > 0 })
                foreach (var item in items.Where(i => selectedPaths.Contains(i.Path)))
                    ExtractFileListPanel.SelectedItems.Add(item);
            _extractFileListPanelBuiltFor = _extractFileList;
            _suppressExtractFileListSelection = false;
        }

        UpdateExtractFileListHeaderText();
    }

    private void UpdateExtractFileListHeaderText()
    {
        var selectedCount = ExtractFileListPanel.SelectedItems.Count;
        TxtExtractFileListHeader.Text = _extractFileList.Count == 0 ? "ファイル一覧"
            : selectedCount > 1 ? $"ファイル一覧（{_extractFileList.Count:N0}件 / {selectedCount}件選択中）"
            : $"ファイル一覧（{_extractFileList.Count:N0}件）";
    }

    private void ExtractFileListPanel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressExtractFileListSelection) return;
        UpdateExtractFileListHeaderText();
    }

    /// <summary>ダブルクリックしたファイルを開く。以降の前後移動は検索結果の並びになる。</summary>
    private void ExtractFileListPanel_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var idx = ExtractFileListPanel.SelectedIndex;
        if (idx < 0 || idx >= _extractFileList.Count) return;
        _folderRoot = null;
        LoadArchive(_extractFileList[idx]);
    }

    private void BtnOpenTopExtractFile_Click(object sender, RoutedEventArgs e)
    {
        if (_extractFileList.Count == 0) return;
        _folderRoot = null;
        LoadArchive(_extractFileList[0]);
        ExtractFileListPanel.SelectedIndex = 0;
        ExtractFileListPanel.ScrollIntoView(ExtractFileListPanel.Items[0]);
    }

    private void BtnSelectCurrentExtractFile_Click(object sender, RoutedEventArgs e)
    {
        if (_extractFileIndex < 0 || _extractFileIndex >= ExtractFileListPanel.Items.Count) return;
        ExtractFileListPanel.SelectedIndex = _extractFileIndex;
        ExtractFileListPanel.ScrollIntoView(ExtractFileListPanel.Items[_extractFileIndex]);
    }

    private void ExtractFileListContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool singleSelection = ExtractFileListPanel.SelectedItems.Count == 1;
        MenuOpenExtractFileInExplorer.IsEnabled = singleSelection;
        MenuOpenExtractFileWithDefault.IsEnabled = singleSelection;
        // 移動先は左ペインのアクションボタン（現在のプリセット）に登録してあるフォルダ
        var paths = ExtractFileListPanel.SelectedItems.Cast<ExtractFileListItem>().Select(i => i.Path).ToList();
        BuildMoveFilesSubmenu(MenuMoveExtractFiles, paths.Count,
            _extractActions.Select(a => (a.Label, a.Folder, a.Copy)),
            (folder, copy) => BulkMoveExtractFiles(paths, folder, copy));
    }

    private void BtnOpenExtractFileInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (ExtractFileListPanel.SelectedItems.Count != 1) return;
        OpenFileLocationInExplorer(((ExtractFileListItem)ExtractFileListPanel.SelectedItems[0]!).Path);
    }

    private void BtnOpenExtractFileWithDefault_Click(object sender, RoutedEventArgs e)
    {
        if (ExtractFileListPanel.SelectedItems.Count != 1) return;
        OpenWithDefaultProgram(((ExtractFileListItem)ExtractFileListPanel.SelectedItems[0]!).Path);
    }

    /// <summary>ファイル一覧で複数選択したファイルを、アクションボタンの移動先へまとめて移動（コピー指定のボタンならコピー）する。</summary>
    private async void BulkMoveExtractFiles(List<string> paths, string targetFolder, bool copy)
    {
        if (paths.Count == 0) return;
        var verb = copy ? "コピー" : "移動";
        if (new Dialogs.ConfirmDialog($"選択した{paths.Count}件を「{targetFolder}」へ{verb}しますか？") { Owner = this }.ShowDialog() != true)
            return;

        var donePaths = await BulkTransferFilesAsync(paths, targetFolder, copy, graduateDomain: null);
        if (donePaths.Count == 0) return;

        SetStatus($"{donePaths.Count}件を{verb}しました → {Path.GetFileName(targetFolder)}");
        if (!copy) AfterExtractFilesRemovedFromList(donePaths);
    }

    /// <summary>
    /// 検索結果の並びで開いていたファイルをアクションで移動した後、一覧から除いて同じ位置の次のファイルを開く。
    /// AfterTagFileRemovedFromList()の抽出モード版。
    /// </summary>
    private void AfterExtractFileRemovedFromList()
    {
        int oldIdx = _extractFileIndex;
        // フォルダ単位の一覧にも移動前のパスを残さない（後でフォルダから開き直したときに古いパスを辿らないように）
        if (_currentArchiveIndex >= 0 && _currentArchiveIndex < _folderArchives.Count)
            _folderArchives.RemoveAt(_currentArchiveIndex);
        // 参照を変えずに書き換えると、右サイドバーの再描画判定（参照比較）に引っかからず表示が更新されない
        _extractFileList = [.. _extractFileList.Where((_, i) => i != oldIdx)];

        if (_extractFileList.Count == 0 || !_openNextAfterRemove)
        {
            if (_viewerOpen) CloseViewer();
            _archivePath = null;
            LoadCancelledPanel.Visibility = Visibility.Collapsed;
            _extractFileIndex = -1;
            _currentArchiveIndex = -1;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            EmptyMessage.Visibility = Visibility.Visible;
            UpdateNavigation();
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        CloseViewer();
        LoadArchive(_extractFileList[Math.Clamp(oldIdx, 0, _extractFileList.Count - 1)], keepViewer: false);
    }

    /// <summary>
    /// 一覧の右クリックから一括移動したファイルを、検索結果一覧とフォルダ単位の一覧の両方から除く。
    /// 開いていたファイルも移動した場合は、検索結果から開いていたなら検索結果の、フォルダから開いていたならフォルダ内の、
    /// 同じ位置に繰り上がってきたファイルを開く（AfterExtractFileRemovedFromList()の複数ファイル版）。
    /// </summary>
    private void AfterExtractFilesRemovedFromList(HashSet<string> removedPaths)
    {
        bool currentRemoved = _archivePath != null && removedPaths.Contains(_archivePath);
        bool openedFromList = _extractFileIndex >= 0;
        // 開いていたファイルより前で残る件数＝除去後に同じ位置となるインデックス
        int nextExtractIdx = _extractFileList.Take(Math.Max(_extractFileIndex, 0)).Count(p => !removedPaths.Contains(p));
        int nextFolderIdx = _folderArchives.Take(Math.Max(_currentArchiveIndex, 0)).Count(p => !removedPaths.Contains(p));

        // 参照を変えずに書き換えると、右サイドバーの再描画判定（参照比較）に引っかからず表示が更新されない
        _extractFileList = [.. _extractFileList.Where(p => !removedPaths.Contains(p))];
        _folderArchives.RemoveAll(removedPaths.Contains);

        if (!currentRemoved)
        {
            _extractFileIndex = _archivePath != null ? IndexOfExtractFile(_archivePath) : -1;
            _currentArchiveIndex = _archivePath != null
                ? _folderArchives.FindIndex(p => string.Equals(p, _archivePath, StringComparison.OrdinalIgnoreCase))
                : -1;
            UpdateNavigation();
            RebuildExtractFileListPanel();
            return;
        }

        var nextList = openedFromList ? _extractFileList : _folderArchives;
        if (nextList.Count == 0 || !_openNextAfterRemove)
        {
            if (_viewerOpen) CloseViewer();
            _archivePath = null;
            LoadCancelledPanel.Visibility = Visibility.Collapsed;
            _extractFileIndex = -1;
            _currentArchiveIndex = -1;
            ThumbnailGrid.Children.Clear();
            _cards.Clear();
            EmptyMessage.Visibility = Visibility.Visible;
            UpdateNavigation();
            ClearStatusBar();
            RebuildSidebar();
            return;
        }

        var nextIdx = openedFromList ? nextExtractIdx : nextFolderIdx;
        CloseViewer();
        LoadArchive(nextList[Math.Clamp(nextIdx, 0, nextList.Count - 1)], keepViewer: false);
    }

    // ======== VIDEO ========

    private void OpenVideoFile()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "動画|*.mp4;*.mkv;*.avi;*.wmv;*.webm;*.mov;*.flv;*.m4v|すべて|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            PlayVideo(dlg.FileName);
        }
    }

    private void OpenVideoFromFolder(string folder)
    {
        var dlg = new OpenFileDialog
        {
            InitialDirectory = folder.Replace('/', '\\'),
            Filter = "動画|*.mp4;*.mkv;*.avi;*.wmv;*.webm;*.mov;*.flv;*.m4v|すべて|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            PlayVideo(dlg.FileName);
        }
    }

    private void OpenRandomVideoFromFolder(string folder)
    {
        try
        {
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Theme.VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToList();
            if (files.Count == 0)
            {
                SetStatus($"フォルダ内に対象ファイルがありません: {Path.GetFileName(folder)}");
                return;
            }

            string target;
            if (_folderSort == "random")
            {
                // SortFiles は毎回 new Random でシャッフルするので、ここでソートした順序を
                // PlayVideo→BuildVideoFileList のキャッシュに事前シードして再シャッフルを防ぐ。
                // これで PlayVideo を1回しか呼ばず、_currentVideoIndex == 0 も維持できる。
                var sorted = SortFiles(files, _folderSort, _folderSortDir);
                target = sorted[0];
                var targetDir = Path.GetDirectoryName(target);
                if (targetDir == folder)
                {
                    _videoFiles = sorted;
                    _lastVideoDirCache = targetDir;
                    _lastVideoSortMode = _folderSort + ":" + _folderSortDir;
                }
            }
            else
            {
                target = files[new Random().Next(files.Count)];
            }
            PlayVideo(target);
        }
        catch (Exception ex) { SetStatus($"エラー: {ex.Message}"); }
    }

    /// <summary>
    /// trackSiblings: trueの場合（通常の動画モード）は開いたファイルと同じフォルダの動画一覧を自動収集し、
    /// 前後移動に使う。動画タグモードでは独自のファイル一覧（_tagVideoFileList、複数ソースフォルダ横断）を
    /// 使うため、ここでのフォルダ再走査は不要かつ無駄なのでfalseで呼ぶ。
    /// </summary>
    private async void PlayVideo(string path, bool trackSiblings = true)
    {
        StopVideo();
        _videoPath = path;
        EmptyMessage.Visibility = Visibility.Collapsed;
        VideoOverlay.Visibility = Visibility.Visible;
        GridScroller.Visibility = Visibility.Collapsed;
        VideoFileName.Text = Path.GetFileName(path);

        if (trackSiblings)
        {
            BuildVideoFileList();
            UpdateVideoNavigation();
        }
        else
        {
            UpdateNavigation();
        }
        RebuildSidebar();
        RefreshCurrentTagFileListDisplay(); // ファイル一覧の「今再生中」マークを更新（_tagVideoFileListの並び順自体は変えない）

        // Show loading overlay
        BtnCancelLoad.Visibility = Visibility.Collapsed;
        ProgressOverlay.Visibility = Visibility.Visible;
        ProgressText.Text = "動画を開いています...";
        LoadProgress.IsIndeterminate = true;

        try
        {
            // 起動時に走らせた初期化Taskを待つだけ。通常は既に完了しているので即座に進む。
            _libVlc = await EnsureLibVlcAsync();

            _vlcPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVlc!);
            _vlcPlayer.Volume = _videoVolume;
            VolumeSlider.Value = _videoVolume;
            VolumeText.Text = $"{_videoVolume}%";

            // Create VideoView dynamically and add to visual tree
            CreateVideoView();
            _videoView!.MediaPlayer = _vlcPlayer;

            // Use file path directly (not Uri) to avoid encoding issues with Japanese characters
            using var media = new Media(_libVlc!, path, FromType.FromPath);
            await Task.Run(() => media.Parse(MediaParseOptions.ParseLocal));
            _vlcPlayer.Playing += VlcPlayer_Playing;
            _vlcPlayer.Play(media);

            _videoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _videoTimer.Tick += VideoUpdateLoop;
            _videoTimer.Start();

            SetStatus($"再生中: {Path.GetFileName(path)}");
            UpdateFileSize(path);
        }
        catch (Exception ex)
        {
            ShowError($"動画再生に失敗しました:\n{ex.Message}");
        }
        finally
        {
            LoadProgress.IsIndeterminate = false;
            ProgressOverlay.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>一部のAVI(AC3音声等)でlibVLCが音声トラックを自動選択しないことがあるため、
    /// 再生開始時に未選択(-1)なら明示的に先頭の音声トラックを選択する。</summary>
    private void VlcPlayer_Playing(object? sender, EventArgs e)
    {
        var player = _vlcPlayer;
        if (player == null) return;
        if (player.AudioTrack < 0)
        {
            var candidates = player.AudioTrackDescription.Where(t => t.Id != -1).ToArray();
            if (candidates.Length > 0)
                player.SetAudioTrack(candidates[0].Id);
        }
    }

    private void StopVideo()
    {
        _videoTimer?.Stop();
        _videoTimer = null;

        if (_vlcPlayer != null)
        {
            try
            {
                _vlcPlayer.Stop();
                var media = _vlcPlayer.Media;
                _vlcPlayer.Media = null;
                media?.Dispose();
                if (_videoView != null)
                    _videoView.MediaPlayer = null;
                _vlcPlayer.Dispose();
            }
            catch { }
            _vlcPlayer = null;

            Thread.Sleep(100);
        }

        // VideoViewをビジュアルツリーから完全除去（WindowsFormsHostのフォーカス問題を根治）
        DestroyVideoView();
    }

    /// <summary>
    /// libVLCの初期化を1度だけ行い、そのTaskを共有する。起動時に呼んで裏で進めておき、
    /// 再生側は同じTaskをawaitする。UIスレッドからのみ呼ぶ前提なので競合しない。
    /// </summary>
    private Task<LibVLC> EnsureLibVlcAsync()
    {
        return _libVlcInit ??= Task.Run(() =>
        {
            Core.Initialize();
            return new LibVLC("--no-xlib", "--quiet", "--no-video-title-show");
        });
    }

    private void CreateVideoView()
    {
        if (_videoView != null) return;
        _videoView = new LibVLCSharp.WPF.VideoView { Background = System.Windows.Media.Brushes.Black };
        // LibVLCSharp.WPFのVideoViewはWPF要素ではなくCreateWindowExで作った生HWNDに描画するため、
        // 上のBackground（WPF側）はHWNDに覆われて効かない。HWNDのクラス背景ブラシが既定で白なので、
        // libVLCが最初のフレームを描くまでの間や再描画時に白が見えてしまう。黒に差し替えておく。
        _videoView.Loaded += VideoView_Loaded;
        // Airspace overlay for mouse events
        var overlay = new Grid { Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(1, 0, 0, 0)) };
        overlay.MouseLeftButtonDown += VideoSurface_Click;
        overlay.MouseWheel += VideoSurface_MouseWheel;
        overlay.MouseUp += (s, e) =>
        {
            if (e.ChangedButton == MouseButton.XButton1) { NavigateVideo(-1); e.Handled = true; }
            else if (e.ChangedButton == MouseButton.XButton2) { NavigateVideo(1); e.Handled = true; }
        };
        _videoView.Content = overlay;
        VideoViewHost.Children.Add(_videoView);
    }

    private void DestroyVideoView()
    {
        if (_videoView == null) return;
        _videoView.Loaded -= VideoView_Loaded;
        VideoViewHost.Children.Remove(_videoView);
        _videoView.Dispose();
        _videoView = null;
    }

    // 動画HWNDの背景を黒にする（白の出所。詳細はCreateVideoViewのコメント）
    private const int GclpHbrBackground = -10;
    private const int StockBlackBrush = 4;
    private static bool _videoHwndClassPainted;

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern uint SetClassLong32(IntPtr hWnd, int nIndex, uint dwNewLong);

    private void VideoView_Loaded(object sender, RoutedEventArgs e)
    {
        // Loaded時点でまだHwndHostがツリーに現れていない場合があるので、取れなければ一度だけ
        // レイアウト後に再試行する
        if (!TryPaintVideoHwndBlack())
            Dispatcher.BeginInvoke(new Action(() => TryPaintVideoHwndBlack()), DispatcherPriority.Loaded);
    }

    private bool TryPaintVideoHwndBlack()
    {
        // 背景ブラシはウィンドウクラス単位なので、一度差し替えれば以降のVideoViewにも効く
        if (_videoHwndClassPainted) return true;
        if (_videoView == null) return false;
        try
        {
            var hwnd = FindHwndHostHandle(_videoView);
            if (hwnd == IntPtr.Zero) return false;

            var black = GetStockObject(StockBlackBrush);
            if (black == IntPtr.Zero) return false;

            if (IntPtr.Size == 8)
                SetClassLongPtr64(hwnd, GclpHbrBackground, black);
            else
                SetClassLong32(hwnd, GclpHbrBackground, (uint)black.ToInt32());

            _videoHwndClassPainted = true;
            return true;
        }
        catch
        {
            // 取れなくても再生自体には影響しないので黙って諦める（白が残るだけ）
            return false;
        }
    }

    private static IntPtr FindHwndHostHandle(DependencyObject root)
    {
        if (root is System.Windows.Interop.HwndHost host)
        {
            try { return host.Handle; }
            catch { return IntPtr.Zero; }
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindHwndHostHandle(VisualTreeHelper.GetChild(root, i));
            if (found != IntPtr.Zero) return found;
        }
        return IntPtr.Zero;
    }

    private string? _lastVideoDirCache;
    private string? _lastVideoSortMode;

    private void BuildVideoFileList(bool forceReshuffle = false)
    {
        if (_videoPath == null) return;
        var dir = Path.GetDirectoryName(_videoPath);
        if (dir == null) return;

        // Skip rebuild if same folder, same sort mode, and not forced (preserves random order)
        var sortKey = _folderSort + ":" + _folderSortDir;
        if (!forceReshuffle && dir == _lastVideoDirCache && sortKey == _lastVideoSortMode && _videoFiles.Count > 0)
        {
            _currentVideoIndex = _videoFiles.FindIndex(f =>
                string.Equals(Path.GetFullPath(f), Path.GetFullPath(_videoPath!), StringComparison.OrdinalIgnoreCase));
            return;
        }

        try
        {
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => Theme.VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToList();

            files = SortFiles(files, _folderSort, _folderSortDir);

            _videoFiles = files;
            _lastVideoDirCache = dir;
            _lastVideoSortMode = sortKey;
            _currentVideoIndex = _videoFiles.FindIndex(f =>
                string.Equals(Path.GetFullPath(f), Path.GetFullPath(_videoPath!), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            _videoFiles = [];
            _currentVideoIndex = -1;
        }
    }

    private void UpdateVideoNavigation()
    {
        TxtCurrentFile.Text = _videoPath != null ? Path.GetFileName(_videoPath) : "";
        TxtFilePosition.Text = _videoPath != null ? $"({_currentVideoIndex + 1}/{_videoFiles.Count})" : "";
        TxtPrevFile.Text = _currentVideoIndex > 0 ? Path.GetFileName(_videoFiles[_currentVideoIndex - 1]) : "";
        TxtNextFile.Text = _currentVideoIndex < _videoFiles.Count - 1 ? Path.GetFileName(_videoFiles[_currentVideoIndex + 1]) : "";
    }

    private void BtnVideoPrev_Click(object sender, RoutedEventArgs e) => NavigateFile(-1);
    private void BtnVideoNext_Click(object sender, RoutedEventArgs e) => NavigateFile(1);

    private void NavigateVideo(int delta)
    {
        if (_videoFiles.Count == 0 || _currentVideoIndex < 0) return;
        int newIdx = _currentVideoIndex + delta;
        if (newIdx >= 0 && newIdx < _videoFiles.Count)
        {
            PlayVideo(_videoFiles[newIdx]);
        }
    }

    private void VideoUpdateLoop(object? sender, EventArgs e)
    {
        if (_vlcPlayer == null) return;

        var state = _vlcPlayer.State;
        var length = _vlcPlayer.Length;
        var time = _vlcPlayer.Time;

        if (length > 0 && !_seekDragging)
        {
            DrawSeekBar(time, length);
        }

        VideoTimeText.Text = $"{FormatTime(time)} / {FormatTime(length)}";

        BtnPlayPause.Content = state == VLCState.Playing ? "⏸" : "▶";

        // End-of-video auto-action (guard to fire only once per end)
        if (state == VLCState.Ended && !_videoEndHandled)
        {
            _videoEndHandled = true;
            switch (_videoEndAction)
            {
                case "loop":
                    RestartVideoFrom(0);
                    break;
                case "next":
                    if (_currentVideoIndex < _videoFiles.Count - 1)
                        NavigateVideo(1);
                    break;
                // "stop": do nothing (default behavior)
            }
        }
        else if (state == VLCState.Playing)
        {
            _videoEndHandled = false;
        }
    }

    private void DrawSeekBar(long time, long length)
    {
        ActiveSeekCanvas.Children.Clear();
        double w = ActiveSeekCanvas.ActualWidth;
        double h = ActiveSeekCanvas.ActualHeight;
        if (w <= 0) return;

        double ratio = length > 0 ? (double)time / length : 0;

        // Track background
        var trackBg = new System.Windows.Shapes.Rectangle
        {
            Width = w, Height = 4,
            Fill = Theme.BorderBrush,
            RadiusX = 2, RadiusY = 2
        };
        Canvas.SetLeft(trackBg, 0);
        Canvas.SetTop(trackBg, (h - 4) / 2);
        ActiveSeekCanvas.Children.Add(trackBg);

        // Filled track
        var trackFill = new System.Windows.Shapes.Rectangle
        {
            Width = w * ratio, Height = 4,
            Fill = Theme.AccentBrush,
            RadiusX = 2, RadiusY = 2
        };
        Canvas.SetLeft(trackFill, 0);
        Canvas.SetTop(trackFill, (h - 4) / 2);
        ActiveSeekCanvas.Children.Add(trackFill);

        // Knob
        var knob = new System.Windows.Shapes.Ellipse
        {
            Width = 12, Height = 12,
            Fill = Theme.TextBrush
        };
        Canvas.SetLeft(knob, w * ratio - 6);
        Canvas.SetTop(knob, (h - 12) / 2);
        ActiveSeekCanvas.Children.Add(knob);
    }

    private void SeekBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        SeekToPosition(e.GetPosition(ActiveSeekCanvas).X);
        ActiveSeekCanvas.CaptureMouse();
    }

    private void SeekBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_seekDragging)
            SeekToPosition(e.GetPosition(ActiveSeekCanvas).X);
    }

    private void SeekBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = false;
        ActiveSeekCanvas.ReleaseMouseCapture();
    }

    private void SeekToPosition(double x)
    {
        if (_vlcPlayer == null || _vlcPlayer.Length <= 0) return;
        double ratio = Math.Clamp(x / ActiveSeekCanvas.ActualWidth, 0, 1);
        long newTime = (long)(ratio * _vlcPlayer.Length);

        // ドラッグ中は定期更新での描き直しが止まるので、タッチモードでは指の位置にすぐつまみを追従させる
        if (_touchMode) DrawSeekBar(newTime, _vlcPlayer.Length);

        if (_vlcPlayer.State == VLCState.Ended || _vlcPlayer.State == VLCState.Stopped)
        {
            RestartVideoFrom(ratio);
        }
        else
        {
            _vlcPlayer.Time = newTime;
        }
    }

    private void RestartVideoFrom(double position)
    {
        if (_vlcPlayer == null || _libVlc == null || _videoPath == null) return;
        using var media = new Media(_libVlc, _videoPath, FromType.FromPath);
        _vlcPlayer.Play(media);
        _vlcPlayer.Position = (float)position;
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_vlcPlayer == null) return;

        if (_vlcPlayer.State == VLCState.Ended || _vlcPlayer.State == VLCState.Stopped)
        {
            RestartVideoFrom(0);
        }
        else if (_vlcPlayer.State == VLCState.Playing)
        {
            _vlcPlayer.Pause();
        }
        else
        {
            _vlcPlayer.Play();
        }
    }

    private void VideoSurface_Click(object sender, MouseButtonEventArgs e)
    {
        // タッチモードは常に全画面に近い構成なのでシアターモードは使わず、タップのたびに再生/一時停止を切り替える
        if (e.ClickCount == 2 && !_touchMode)
        {
            ToggleVideoTheaterMode();
            e.Handled = true;
            return;
        }
        BtnPlayPause_Click(sender, e);
    }

    private void ToggleVideoTheaterMode()
    {
        _videoTheaterMode = !_videoTheaterMode;
        // Root Grid > Row 0 = Header, Row 2 = StatusBar
        var rootGrid = (Grid)Content;
        var headerRow = rootGrid.RowDefinitions[0];
        var statusRow = rootGrid.RowDefinitions[2];
        var sidebarCol = LeftSidebarCol;

        if (_videoTheaterMode)
        {
            headerRow.Height = new GridLength(0);
            statusRow.Height = new GridLength(0);
            // MinWidthが立っていると幅0が効かず細く残ってしまうため、シアターモード中だけ外す
            sidebarCol.MinWidth = 0;
            RightSidebarCol.MinWidth = 0;
            sidebarCol.Width = new GridLength(0);
            RightSidebarCol.Width = new GridLength(0);
            RightSidebarSplitterCol.Width = new GridLength(0);
        }
        else
        {
            headerRow.Height = new GridLength(56);
            statusRow.Height = new GridLength(30);
            sidebarCol.MinWidth = 180;
            RightSidebarCol.MinWidth = 200;
            sidebarCol.Width = new GridLength(_leftSidebarWidth);
            bool showRightSidebar = _mode == "extract" || _mode == "tag" || _mode == "tagvideo";
            RightSidebarCol.Width = showRightSidebar ? new GridLength(_rightSidebarWidth) : new GridLength(0);
            RightSidebarSplitterCol.Width = showRightSidebar ? new GridLength(6) : new GridLength(0);
        }
    }

    private void VideoSurface_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vlcPlayer == null) return;
        var length = _vlcPlayer.Length;
        if (length > 0)
        {
            long skip = _videoScrollAmount switch
            {
                "percent1" => length / 100,
                "percent5" => length / 20,
                "percent10" => length / 10,
                _ => long.Parse(_videoScrollAmount) * 1000
            };
            long newTime = Math.Clamp(_vlcPlayer.Time + (e.Delta > 0 ? -skip : skip), 0, length);
            _vlcPlayer.Time = newTime;
        }
        e.Handled = true;
    }

    private void VideoScrollAmount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag)
            _videoScrollAmount = tag;
    }

    private void VideoSkip_Click(object sender, RoutedEventArgs e)
    {
        if (_vlcPlayer == null || sender is not Button btn || btn.Tag is not string tagStr) return;
        if (!int.TryParse(tagStr, out int seconds)) return;

        var length = _vlcPlayer.Length;
        if (length <= 0) return;

        long newTime = Math.Clamp(_vlcPlayer.Time + seconds * 1000L, 0, length);

        if (_vlcPlayer.State == VLCState.Ended || _vlcPlayer.State == VLCState.Stopped)
        {
            RestartVideoFrom((double)newTime / length);
        }
        else
        {
            _vlcPlayer.Time = newTime;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _videoVolume = (int)e.NewValue;
        if (VolumeText != null) VolumeText.Text = $"{_videoVolume}%";
        if (_vlcPlayer != null) _vlcPlayer.Volume = _videoVolume;
        // スライダー手動操作でミュート解除
        if (_isMuted && _videoVolume > 0)
        {
            _isMuted = false;
            if (BtnMute != null) BtnMute.Content = "🔊";
        }
    }

    private void BtnMute_Click(object sender, RoutedEventArgs e)
    {
        if (_isMuted)
        {
            _isMuted = false;
            VolumeSlider.Value = _volumeBeforeMute;
            BtnMute.Content = "🔊";
        }
        else
        {
            _isMuted = true;
            _volumeBeforeMute = _videoVolume;
            VolumeSlider.Value = 0;
            BtnMute.Content = "🔇";
        }
    }

    private void VolumeSlider_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var delta = e.Delta > 0 ? 5 : -5;
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);
        e.Handled = true;
    }

    private void VideoEndAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag)
            _videoEndAction = tag;
    }

    private void UpdateVideoEndActionButtons()
    {
        RbEndStop.IsChecked = _videoEndAction == "stop";
        RbEndLoop.IsChecked = _videoEndAction == "loop";
        RbEndNext.IsChecked = _videoEndAction == "next";
    }

    private void UpdateVideoScrollButtons()
    {
        RbScroll10s.IsChecked = _videoScrollAmount == "10";
        RbScroll30s.IsChecked = _videoScrollAmount == "30";
        RbScroll1m.IsChecked = _videoScrollAmount == "60";
        RbScroll5m.IsChecked = _videoScrollAmount == "300";
        RbScroll1p.IsChecked = _videoScrollAmount == "percent1";
        RbScroll5p.IsChecked = _videoScrollAmount == "percent5";
        RbScroll10p.IsChecked = _videoScrollAmount == "percent10";
    }

    private void BtnCloseVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_videoTheaterMode) ToggleVideoTheaterMode();
        StopVideo();
        _videoPath = null;
        VideoOverlay.Visibility = Visibility.Collapsed;
        EmptyMessage.Visibility = Visibility.Visible;
        RebuildSidebar();
        ClearStatusBar();
    }

    // ======== KEYBOARD ========

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        // Don't handle keys when typing in text boxes
        if (e.OriginalSource is TextBox) return;

        // Ctrl+A: Select all (must check before plain A)
        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SelectAll();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.A:
            case Key.Left:
                if (_viewerOpen)
                    ViewerNavigate(-1);
                else
                    NavigateFile(-1);
                e.Handled = true;
                break;
            case Key.D:
            case Key.Right:
                if (_viewerOpen)
                    ViewerNavigate(1);
                else
                    NavigateFile(1);
                e.Handled = true;
                break;
            case Key.Escape:
                if (_videoTheaterMode)
                    ToggleVideoTheaterMode();
                else if (_viewerOpen)
                    CloseViewer();
                else
                    BtnClearSelection_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Delete:
                if (_mode == "image" && _selectStart.HasValue && !string.IsNullOrEmpty(_imageTrashFolder))
                {
                    ExecuteImageAction(new ActionItem { Label = "ゴミ箱", Folder = _imageTrashFolder, Copy = false });
                    e.Handled = true;
                }
                break;


        }
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        // Mouse side buttons: XButton1 = back, XButton2 = forward
        if (e.ChangedButton == MouseButton.XButton1)
        {
            NavigateFile(-1);
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.XButton2)
        {
            NavigateFile(1);
            e.Handled = true;
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mode == "tagvideo" && RightSidebar.IsVisible && TagVideoFileListPanel.IsMouseOver)
        {
            // ファイル一覧上ではリスト自身のスクロールに任せる（動画のスキップ等に奪われないように）
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // 1枚表示中は画像そのものを拡大縮小する（サイドバー上は従来どおりサムネイルサイズ変更）
            if (_viewerOpen && ViewerOverlay.IsMouseOver)
                ZoomViewer(e.Delta > 0 ? 1 : -1, e);
            else
                ZoomThumbnails(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }

        // タグ閲覧/タグ動画: 左ペイン上のホイールは常にここで自前駆動する（ズーム中/通常時どちらも共通）。
        // 中カテゴリ内スクロール枠（_tagCategoryScrollers）に乗っていればそれをまず動かし、既に端まで
        // スクロール済みならそこから先は左ペイン全体（SidebarScroller）に委ねる。ネストしたScrollViewer
        // 自身のネイティブなホイール処理には頼らない（動的に作り直す要素では不安定なため）。
        if ((_mode == "tag" || _mode == "tagvideo") && SidebarScroller.IsMouseOver)
        {
            var hovered = _tagCategoryScrollers.FirstOrDefault(s => s.IsMouseOver);
            if (hovered != null)
            {
                bool canScrollFurther = e.Delta > 0
                    ? hovered.VerticalOffset > 0.5
                    : hovered.VerticalOffset < hovered.ScrollableHeight - 0.5;
                if (canScrollFurther)
                    hovered.ScrollToVerticalOffset(hovered.VerticalOffset - e.Delta);
                else
                    SidebarScroller.ScrollToVerticalOffset(SidebarScroller.VerticalOffset - e.Delta);
            }
            else
            {
                SidebarScroller.ScrollToVerticalOffset(SidebarScroller.VerticalOffset - e.Delta);
            }
            e.Handled = true;
            return;
        }

        if (_mode == "video" || _mode == "tagvideo") return;

        if ((_mode == "tag" && RightSidebar.IsVisible && TagFileListPanel.IsMouseOver) ||
            (_mode == "extract" && RightSidebar.IsVisible && ExtractFileListPanel.IsMouseOver))
        {
            // ファイル一覧上ではリスト自身のスクロールに任せる（ビューアーのナビゲーション等に奪われないように）
        }
        else if (_viewerOpen)
        {
            if (SidebarScroller.IsMouseOver)
            {
                SidebarScroller.ScrollToVerticalOffset(SidebarScroller.VerticalOffset - e.Delta);
            }
            else if (RightSidebar.IsVisible && RightSidebarScroller.IsMouseOver)
            {
                RightSidebarScroller.ScrollToVerticalOffset(RightSidebarScroller.VerticalOffset - e.Delta);
            }
            else
            {
                ViewerWheel(e);
            }
            e.Handled = true;
        }
        else if (!e.Handled && GridScroller.IsMouseOver)
        {
            // 一覧表示のスクロール量を増やす
            GridScroller.ScrollToVerticalOffset(GridScroller.VerticalOffset - e.Delta * 2);
            e.Handled = true;
        }
    }


    // ======== DRAG & DROP ========

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var files = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        if (files.Length == 0) return;

        var file = files[0];
        var ext = Path.GetExtension(file).ToLowerInvariant();

        if (Directory.Exists(file))
        {
            if (_mode != "image") SwitchMode("image");
            LoadImageFolder(file);
            return;
        }

        // 動画・アーカイブはタグ動画／タグ閲覧モードで開く（ファイル一覧には追加しない）。
        // Dropハンドラ内はOLEのDoDragDropコールバック中なので、VLC/HWND生成やアーカイブ読込は
        // BeginInvokeでコールバックを抜けてから行う。
        if (Theme.VideoExtensions.Contains(ext))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_mode != "tagvideo") SwitchMode("tagvideo");
                PlayVideo(file, trackSiblings: false);
            });
        }
        else if (Theme.ImageExtensions.Contains(ext))
        {
            if (_mode != "image") SwitchMode("image");
            LoadImageFolder(Path.GetDirectoryName(file)!);
        }
        else if (Theme.ArchiveExtensions.Contains(ext))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_mode != "tag") SwitchMode("tag");
                _folderRoot = null;
                LoadArchive(file);
            });
        }
    }

    // ======== UNDO ========

    private void RecordUndo(string src, string dst, string mode)
    {
        _undoSrc = dst;  // 現在ファイルがある場所
        _undoDst = src;  // 元あった場所
        _undoMode = mode;
    }

    private void BuildUndoButton()
    {
        if (_undoSrc == null) return;
        AddSidebarSeparator();
        var undoBtn = CreateSidebarButton($"↩ 戻す: {Path.GetFileName(_undoDst)}", () => ExecuteUndo());
        undoBtn.ToolTip = $"{_undoSrc} → {_undoDst}";
        LeftSidebar.Children.Add(undoBtn);
    }

    private void ClearUndo()
    {
        _undoSrc = null;
        _undoDst = null;
        _undoMode = null;
    }

    private async void ExecuteUndo()
    {
        if (_undoSrc == null || _undoDst == null) { SetStatus("戻せる操作がありません"); return; }
        if (!File.Exists(_undoSrc)) { SetStatus($"ファイルが見つかりません: {Path.GetFileName(_undoSrc)}"); ClearUndo(); return; }

        var src = _undoSrc;
        var dst = _undoDst;
        var mode = _undoMode;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            if (File.Exists(dst))
            {
                var resolution = ResolveConflict(src, dst);
                if (resolution == "skip") return;
                if (resolution == "rename") dst = MakeUniquePath(dst);
            }

            // 現在再生中の動画なら停止
            if (mode == "video" && _videoPath == src) StopVideo();

            await MoveFileWithProgress(src, dst, $"戻し中: {Path.GetFileName(src)}...");

            SetStatus($"戻しました: {Path.GetFileName(dst)}");
            ClearUndo();
            RebuildSidebar();
        }
        catch (Exception ex)
        {
            ShowError($"元に戻す操作に失敗しました:\n{ex.Message}");
        }
    }

    // ======== HELPERS ========

    private void SetStatus(string text)
    {
        TxtStatus.Text = text;
    }

    private void UpdateFileSize(string? path)
    {
        if (path != null && File.Exists(path))
        {
            try
            {
                var fi = new FileInfo(path);
                TxtFileSize.Text = FormatSize(fi.Length);
                TxtFileDates.Text = FormatDates(fi.CreationTime, fi.LastWriteTime);
                return;
            }
            catch { }
        }
        TxtFileSize.Text = "";
        TxtFileDates.Text = "";
    }

    private static string FormatDates(DateTime created, DateTime modified)
    {
        return $"作成 {created:yyyy-MM-dd HH:mm}  |  更新 {modified:yyyy-MM-dd HH:mm}";
    }

    private string? GetCurrentDisplayName()
    {
        string? path = _mode switch
        {
            "video" or "tagvideo" => _videoPath,
            "image" => _imageFolderPath,
            _ => _archivePath
        };
        if (string.IsNullOrEmpty(path)) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrEmpty(name) ? null : name;
    }

    private void TxtStatus_Click(object sender, MouseButtonEventArgs e)
    {
        var name = GetCurrentDisplayName();
        if (name != null) Clipboard.SetText(name);
    }

    private void BtnSearchWeb_Click(object sender, RoutedEventArgs e) => OpenWebSearch(GetCurrentDisplayName());

    /// <summary>タグ閲覧/タグ動画の作品名欄下のボタンから、現在のファイル名でWeb検索する。</summary>
    private void SearchWebByFileName() => OpenWebSearch(GetCurrentDisplayName());

    /// <summary>タグ閲覧/タグ動画の作品名欄下のボタンから、現在の作品名でWeb検索する。</summary>
    private void SearchWebByWorkTitle()
    {
        var title = GetCurrentWorkTitle();
        if (string.IsNullOrEmpty(title))
        {
            SetStatus("作品名が設定されていません");
            return;
        }
        OpenWebSearch(title);
    }

    private void OpenWebSearch(string? name)
    {
        if (string.IsNullOrEmpty(name)) return;

        var query = Uri.EscapeDataString(name);
        var url = $"https://duckduckgo.com/?ia=web&origin=funnel_home_website&t=h_&q={query}";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError($"ブラウザを開けませんでした:\n{ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        var dlg = new ErrorDialog(message) { Owner = this, Topmost = true };
        dlg.Loaded += (_, _) => { dlg.Activate(); dlg.Topmost = false; };
        dlg.ShowDialog();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
    }

    private static string FormatTime(long ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
    }
}
