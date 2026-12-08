using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;

using ImageOrganizer.ViewModel;

using JLR.Utility.WinUI;
using JLR.Utility.WinUI.Graphics;
using JLR.Utility.WinUI.Messaging;
using JLR.Utility.WinUI.ViewModel;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.System;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace ImageOrganizer.Controls
{
    public sealed partial class ImagePresenterControl : UserControl
    {
        #region Constants
        // The fraction of the video memory budget that the cache fills when it sizes itself, which leaves room
        // for the swap chain, for images while they are decoded, and for other applications
        private const double AutoCacheMemoryFraction = 0.75;

        // How long, in milliseconds, the video memory budget is relied on before it is read again
        private const int VideoMemoryBudgetLifetime = 5000;
        #endregion

        #region Fields
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _renderTimer;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _autoAdvanceTimer;
        private readonly LruBitmapCache _bitmapCache;
        private readonly InputCursor _primaryCursor, _hoverCursor, _dragCursor;
        private readonly InputCursor _dragWECursor, _dragNSCursor, _dragNESWCursor, _dragNWSECursor;
        private readonly List<ImagePresenterLayer> _layers;

        // The image that was displayed before the current one, in the view that it is overlaid in.
        // It is kept whether or not it is being overlaid, so that it is there when the overlay is turned on.
        private ImagePresenterLayer? _previousImageLayer;

        // The folder of the displayed image, whose images decide whether the previous image can be overlaid
        private ViewModelFolder? _overlayFolder;
        private bool _isOverlayUpdatePending;
        private int _mediaIndex, _mediaTotal;
        private int _isPreCaching;
        private long _videoMemoryBudgetTime;
        private bool _isScaling = false;
        private bool _autoAdvancePreviouslyActive = false;
        private Point _previousPointerPosition = new(0, 0);
        private ICanvasBrush? _alignmentGridPrimaryBrush, _alignmentGridSecondaryBrush, _cropRectangleBrush;
        private CanvasGeometry? _alignmentGridPrimaryGeometry, _alignmentGridSecondaryGeometry;
        private readonly HighlightsAndShadowsEffect _toneEffect = new();
        private readonly GrayscaleEffect _previousImageGrayscaleEffect = new();
        private Size _alignmentGridGeometrySize;
        private float _alignmentGridGeometryThickness;
        #endregion

        #region Properties
        public ProjectManager ViewModel => (ProjectManager)DataContext;
        #endregion

        #region Constructor
        public ImagePresenterControl()
        {
            InitializeComponent();
            DataContext = App.Current.Services.GetService<ProjectManager>();

            // Initialize cursors
            _primaryCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
            _hoverCursor = InputSystemCursor.Create(InputSystemCursorShape.Cross);
            _dragCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
            _dragWECursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            _dragNSCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
            _dragNESWCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest);
            _dragNWSECursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast);

            // Initialize render timer
            _renderTimer = DispatcherQueue.CreateTimer();
            _renderTimer.IsRepeating = true;
            _renderTimer.Tick += RenderTimer_Tick;

            // Initialize auto-advance timer
            _autoAdvanceTimer = DispatcherQueue.CreateTimer();
            _autoAdvanceTimer.IsRepeating = true;
            _autoAdvanceTimer.Interval = TimeSpan.FromMilliseconds(AutoAdvanceRate);
            _autoAdvanceTimer.Tick += AutoAdvanceTimer_Tick;

            // Initialize bitmap cache
            _bitmapCache = new(CacheCapacity);
            UpdateCacheMemoryLimit();

            // Initialize layer list and add the background layer (index 0) to it.
            // The background layer is always present and cannot be removed.
            _layers = [new ImagePresenterLayer(this)];

            // Register for messages
            RegisterMessages();
        }
        #endregion

        #region Public Methods
        public void SetLayerToActiveImage(bool makeActive = true, int layerIndex = 0)
        {
            if (layerIndex < 0 ||
                layerIndex >= _layers.Count ||
                ViewModel.ActiveElement is not ImageFile imageFile)
                return;

            var isActiveLayer = layerIndex == ActiveLayer;

            // The image being replaced is noted while the view of the control is still the one it is displayed in
            if (isActiveLayer)
                SetPreviousImage(_layers[layerIndex], imageFile);

            _layers[layerIndex] = new ImagePresenterLayer(this, imageFile);
            if (makeActive)
                ActiveLayer = layerIndex;

            // While the view is arranged around subjects or a level line that may also be in the new image, it is
            // left as it is until they have been looked for, rather than showing each image's own view in between
            _isSubjectViewDeferred = isActiveLayer && IsViewTracked;
            if (!_isSubjectViewDeferred)
                ApplyTransformPropertiesFromLayer(layerIndex);

            // The new layer starts with an identity transform and a zero quadrilateral.
            // If applying the transform properties above did not change any dependency property
            // values, OnImageTransformChanged never fires, so update the transform explicitly.
            _layers[layerIndex].UpdateTransform();

            //LockTranslation = false;
            //LockScaling = false;
            //LockRotation = false;
            EnableCropMode = false;
            UpdatePreviousImageOverlay();

            // The subjects belong to the image of the active layer.
            // If the active layer changed above, they have already been refreshed.
            if (isActiveLayer)
                RefreshSubjects();
        }

        public void RemoveAllLayers()
        {
            _previousPointerPosition = new(0, 0);
            ImageTranslationX = 0;
            ImageTranslationY = 0;
            ImageRotation = 0;
            ImageScale = 1;

            _layers.Clear();

            LockTranslation = false;
            LockScaling = false;
            LockRotation = false;
            EnableCropMode = false;

            // Add the background layer back to the list
            _layers.Add(new ImagePresenterLayer(this));
            _previousImageLayer = null;
            UpdatePreviousImageOverlay();
            RefreshSubjects();
        }

        /// <summary>
        /// Scales and centers a layer to fit the view. This is an explicit request, so the locks do not apply.
        /// </summary>
        public void ScaleLayerToFit(int layerIndex = 0) => ScaleLayerToFit(layerIndex, false);

        private void ScaleLayerToFit(int layerIndex, bool respectLocks)
        {
            if (layerIndex < 0 || layerIndex >= _layers.Count)
                return;

            if (!respectLocks || !LockScaling)
                ImageScale = _layers[layerIndex].GetFitScale(SwapChainPanel.ActualWidth, SwapChainPanel.ActualHeight);
            if (!respectLocks || !LockTranslation)
            {
                ImageTranslationX = 0;
                ImageTranslationY = 0;
            }
        }

        /// <summary>
        /// Resets the shadow and highlight adjustments to their neutral values.
        /// </summary>
        public void ResetToneAdjustments()
        {
            ImageShadows = 0;
            ImageHighlights = 0;
        }
        #endregion

        #region Dependency Property Callbacks
        private static void OnIsAutoAdvanceActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            if ((bool)e.NewValue)
                ip._autoAdvanceTimer.Start();
            else
                ip._autoAdvanceTimer.Stop();
        }

        private static void OnAutoAdvanceRateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip._autoAdvanceTimer.Interval = TimeSpan.FromMilliseconds((int)e.NewValue);
        }

        private static void OnWindowDpiChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip.EnsureSwapChainDpi();
        }

        private static void OnWindowRefreshRateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip.EnsureRefreshRate();
        }

        private static void OnImageTransformChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            if (e.Property == ImageScaleProperty && !ip._isScaling)
            {
                if (ip.ImageScale < 0)
                {
                    ip.ImageScale = 0;
                    return;
                }

                ip._isScaling = true;
                ip.LinearImageScale = Math.Log2(ip.ImageScale) * 10;
                ip.RelativeImageScale = ip.ImageScale / (ip.ActiveLayerInstance?.GetFitScale(ip.SwapChainPanel.ActualWidth, ip.SwapChainPanel.ActualHeight) ?? 1.0);
                ip._isScaling = false;
            }
            else if (e.Property == LinearImageScaleProperty && !ip._isScaling)
            {
                ip._isScaling = true;
                ip.ImageScale = Math.Pow(2, 0.1 * ip.LinearImageScale);
                ip.RelativeImageScale = ip.ImageScale / (ip.ActiveLayerInstance?.GetFitScale(ip.SwapChainPanel.ActualWidth, ip.SwapChainPanel.ActualHeight) ?? 1.0);
                ip._isScaling = false;
            }
            else if (e.Property == RelativeImageScaleProperty && !ip._isScaling)
            {
                if (ip.RelativeImageScale < 0)
                {
                    ip.RelativeImageScale = 0;
                    return;
                }

                ip._isScaling = true;
                ip.ImageScale = ip.RelativeImageScale * (ip.ActiveLayerInstance?.GetFitScale(ip.SwapChainPanel.ActualWidth, ip.SwapChainPanel.ActualHeight) ?? 1.0);
                ip.LinearImageScale = ip.ImageScale > 0 ? Math.Log2(ip.ImageScale) * 10 : 0;
                ip._isScaling = false;
            }
            else if (e.Property == ImageRotationProperty)
            {
                ip.ImageRotation %= 360.0;
                if (ip.ImageRotation < 0)
                    ip.ImageRotation += 360.0;
            }

            if (!ip._isScaling)
                ip.ActiveLayerInstance?.UpdateTransform();
        }

        private static void OnImageToneAdjustmentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            var clamped = Math.Clamp((double)e.NewValue, -1.0, 1.0);
            if (clamped != (double)e.NewValue)
            {
                ip.SetValue(e.Property, clamped);
                return;
            }

            if (e.Property == ImageShadowsProperty)
                ip._toneEffect.Shadows = (float)clamped;
            else if (e.Property == ImageHighlightsProperty)
                ip._toneEffect.Highlights = (float)clamped;
        }

        private static void OnPreviousImageOpacityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            var clamped = Math.Clamp((double)e.NewValue, 0.0, 1.0);
            if (clamped != (double)e.NewValue)
                ip.PreviousImageOpacity = clamped;
        }

        private static void OnCanvasBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip || ip.SwapChainPanel.SwapChain is null)
                return;

            if (e.Property == AlignmentGridPrimaryBrushProperty)
            {
                ip._alignmentGridPrimaryBrush?.Dispose();
                ip._alignmentGridPrimaryBrush = null;
                ip._alignmentGridPrimaryBrush = ip.AlignmentGridPrimaryBrush.CreateCanvasBrush(ip.SwapChainPanel.SwapChain.Device);
            }
            else if (e.Property == AlignmentGridSecondaryBrushProperty)
            {
                ip._alignmentGridSecondaryBrush?.Dispose();
                ip._alignmentGridSecondaryBrush = null;
                ip._alignmentGridSecondaryBrush = ip.AlignmentGridSecondaryBrush.CreateCanvasBrush(ip.SwapChainPanel.SwapChain.Device);
            }
            else if (e.Property == CropRectangleBrushProperty)
            {
                ip._cropRectangleBrush?.Dispose();
                ip._cropRectangleBrush = null;
                ip._cropRectangleBrush = ip.CropRectangleBrush.CreateCanvasBrush(ip.SwapChainPanel.SwapChain.Device);
            }
            else if (e.Property == SubjectBrushProperty || e.Property == SelectedSubjectBrushProperty)
            {
                ip.EnsureSubjectBrushes(recreate: true);
            }
        }

        private static void OnCacheCapacityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip._bitmapCache.Capacity = ((int)e.NewValue);
        }

        private static void OnCacheMemoryLimitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip.UpdateCacheMemoryLimit();
        }

        private static void OnEnableCropModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            // The crop rectangle covers the image, so it would intercept clicks meant for subjects
            if (ip.EnableCropMode)
                ip.EnableSubjectSelectionMode = false;

            if (ip.ActiveLayerInstance is not { } layer)
                return;

            if (ip.EnableCropMode && layer.ImageFile is not null)
            {
                ip.LockRotation = true;
                ip.ToggleButtonLockRotation.IsEnabled = false;
                ip.ImageRotation = 0;
                layer.CropRectangle = layer.TransformedImageQuadrilateral.BoundingBox;
            }
            else
            {
                ip.LockRotation = false;
                ip.ToggleButtonLockRotation.IsEnabled = true;
                layer.CropRectangle = Rect.Empty;
            }
        }

        private static void OnEnableSubjectSelectionModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            if (ip.EnableSubjectSelectionMode)
                ip.EnableCropMode = false;
            else
                ip.EnableLevelLineDrawing = false;

            ip.UpdateTrackedSubjects();
            ip.UpdateTrackedLevelLine();
            ip.RefreshSubjects();
        }

        private static void OnKeepSubjectSelectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip.UpdateTrackedSubjects();
            ip.UpdateTrackedLevelLine();
            ip.UpdateSubjectStatus();
        }

        private static void OnEnableLevelLineDrawingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            // The level line belongs to subject selection mode, where it is drawn, shown and kept
            if (ip.EnableLevelLineDrawing)
                ip.EnableSubjectSelectionMode = true;
            else
                ip._isDrawingLevelLine = false;
        }

        private static void OnFrameSelectedSubjectsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            // Turning framing off returns an image that was framed to its own view
            ip.UpdateSubjectFraming(restoreView: !ip.FrameSelectedSubjects && ip._subjects.Any(s => s.IsSelected));
        }

        private static void OnOverlayPreviousImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            if (ip.OverlayPreviousImage && !ip.CanOverlayPreviousImage)
            {
                ip.OverlayPreviousImage = false;
                return;
            }

            ip.UpdatePreviousImageCache();
        }

        private static void OnActiveLayerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImagePresenterControl ip)
                return;

            ip.ActiveLayerInstance?.UpdateTransform();

            // The previous image is the one that the layer which was active displayed before its current one
            ip._previousImageLayer = null;
            ip.UpdatePreviousImageOverlay();
            ip.RefreshSubjects();
        }
        #endregion

        #region Event Handlers (UserControl)
        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            EnsureSwapChainDpi();
            EnsureRefreshRate();

            _alignmentGridPrimaryBrush?.Dispose();
            _alignmentGridPrimaryBrush = null;
            _alignmentGridPrimaryBrush = AlignmentGridPrimaryBrush.CreateCanvasBrush(SwapChainPanel.SwapChain.Device);

            _alignmentGridSecondaryBrush?.Dispose();
            _alignmentGridSecondaryBrush = null;
            _alignmentGridSecondaryBrush = AlignmentGridSecondaryBrush.CreateCanvasBrush(SwapChainPanel.SwapChain.Device);

            _cropRectangleBrush?.Dispose();
            _cropRectangleBrush = null;
            _cropRectangleBrush = CropRectangleBrush.CreateCanvasBrush(SwapChainPanel.SwapChain.Device);
        }

        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            IsAutoAdvanceActive = false;
            _renderTimer.Stop();
            SwapChainPanel.RemoveFromVisualTree();
            SwapChainPanel.SwapChain = null;

            _alignmentGridPrimaryGeometry?.Dispose();
            _alignmentGridPrimaryGeometry = null;
            _alignmentGridSecondaryGeometry?.Dispose();
            _alignmentGridSecondaryGeometry = null;

            EnableSubjectSelectionMode = false;
            _subjectDetector?.Dispose();
            _subjectDetector = null;
            _subjectPoseEstimator?.Dispose();
            _subjectPoseEstimator = null;
            _subjectAppearanceEncoder?.Dispose();
            _subjectAppearanceEncoder = null;

            _bitmapCache.Dispose();
        }

        private async void UserControl_KeyboardAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (e.Handled)
                return;

            if (sender.Key == VirtualKey.Escape)
            {
                if (EnableCropMode)
                {
                    EnableCropMode = false;
                    e.Handled = true;
                }
                else if (EnableLevelLineDrawing)
                {
                    EnableLevelLineDrawing = false;
                    e.Handled = true;
                }
                else if (EnableSubjectSelectionMode)
                {
                    EnableSubjectSelectionMode = false;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.Enter)
            {
                if (EnableCropMode && ActiveLayerInstance is { ImageFile: ImageFile imageFile } layer)
                {
                    var sourceCropRect = layer.GetSourceCropRect();
                    if (sourceCropRect.IsEmpty)
                        return;

                    await imageFile.CropAsync(sourceCropRect);
                    EnableCropMode = false;
                    ApplyTransformPropertiesFromLayer(ActiveLayer);
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.Space)
            {
                if (ActiveLayerInstance?.ImageFile is not null)
                {
                    if (IsAutoAdvanceActive)
                        IsAutoAdvanceActive = false;
                    else
                        IsAutoAdvanceActive = true;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.PageDown)
            {
                if (AutoAdvanceRate > 25)
                {
                    AutoAdvanceRate -= 25;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.PageUp)
            {
                if (AutoAdvanceRate < 1000)
                {
                    AutoAdvanceRate += 25;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.F)
            {
                if (ActiveLayerInstance?.ImageFile is not null)
                {
                    if (sender.Modifiers.HasFlag(VirtualKeyModifiers.Control))
                        ImageScale = 1;
                    else
                        ScaleLayerToFit(ActiveLayer);

                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.O)
            {
                if (CanOverlayPreviousImage)
                {
                    OverlayPreviousImage = !OverlayPreviousImage;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.G)
            {
                if (ActiveLayerInstance?.ImageFile is not null)
                {
                    ShowAlignmentGrid = !ShowAlignmentGrid;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.P)
            {
                if (ActiveLayerInstance?.ImageFile is not null)
                {
                    EnableSubjectSelectionMode = !EnableSubjectSelectionMode;
                    e.Handled = true;
                }
            }
            else if (sender.Key == VirtualKey.L)
            {
                if (ActiveLayerInstance?.ImageFile is not null)
                {
                    LockTranslation = !LockTranslation;
                    LockScaling = !LockScaling;
                    LockRotation = !LockRotation;
                    e.Handled = true;
                }
            }
        }

        private void ButtonResetToneAdjustments_Click(object sender, RoutedEventArgs e)
        {
            ResetToneAdjustments();
        }

        private void ButtonForgetAbsentSubjects_Click(object sender, RoutedEventArgs e)
        {
            ForgetAbsentSubjects();
        }

        private void ButtonClearLevelLine_Click(object sender, RoutedEventArgs e)
        {
            ClearLevelLine();
        }
        #endregion

        #region Event Handlers (Timers)
        private void AutoAdvanceTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (ViewModel.GeneralNextCommand.CanExecute(null))
                ViewModel.GeneralNextCommand.Execute(null);
            else
                IsAutoAdvanceActive = false;
        }

        private void RenderTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            using var ds = SwapChainPanel.SwapChain.CreateDrawingSession(Colors.Transparent);

            if (ActiveLayerInstance is not ImagePresenterLayer layer ||
                layer.ImageFile is not ImageFile imageFile ||
                imageFile.Bitmap is not CanvasBitmap bitmap)
            {
                SwapChainPanel.SwapChain.Present();
                return;
            }

            ds.Transform = layer.Transform;
            if (_toneEffect.Shadows == 0f && _toneEffect.Highlights == 0f)
            {
                ds.DrawImage(bitmap, 0, 0);
            }
            else
            {
                _toneEffect.Source = bitmap;
                ds.DrawImage(_toneEffect, 0, 0);
            }

            // The previous image is drawn over the current one, in the view it has of its own
            if (OverlayPreviousImage && _previousImageLayer is { ImageFile.Bitmap: CanvasBitmap previousBitmap } previousLayer)
            {
                // It is given the tone adjustments of the current image, and only then is the color taken out of it
                ICanvasImage previousImage = previousBitmap;
                if (_toneEffect.Shadows != 0f || _toneEffect.Highlights != 0f)
                {
                    _toneEffect.Source = previousBitmap;
                    previousImage = _toneEffect;
                }

                if (IsPreviousImageDesaturated)
                {
                    _previousImageGrayscaleEffect.Source = previousImage;
                    previousImage = _previousImageGrayscaleEffect;
                }

                ds.Transform = previousLayer.Transform;
                ds.DrawImage(previousImage, 0, 0, previousBitmap.Bounds, (float)PreviousImageOpacity);
            }
            ds.Transform = Matrix3x2.Identity;

            DrawSubjects(ds, layer);
            DrawLevelLine(ds, layer);

            // Determine the number of different flag adornments needed
            const float adornDistFromEdge = 25f;
            const float adornSpacing = 10f;
            const float adornSize = 100f;
            const float adornOutlineThickness = 5f;
            var adornOffset = 0;

            for (var i = 1; i <= 4; i++)
            {
                if (imageFile.CheckFlag(i) == false)
                    continue;

                var color = i switch
                {
                    1 => Colors.Gold,
                    2 => Colors.CornflowerBlue,
                    3 => Colors.IndianRed,
                    4 => Colors.ForestGreen,
                    _ => throw new NotImplementedException()
                };

                var xOffset = adornDistFromEdge + adornSpacing + (adornSpacing * adornOffset) + (adornOffset * adornSize);
                var yOffset = adornDistFromEdge + adornSpacing;

                ds.FillEllipse(xOffset + (adornSize / 2),
                               yOffset + (adornSize / 2),
                               adornSize / 2,
                               adornSize / 2,
                               color);

                ds.DrawEllipse(xOffset + (adornSize / 2),
                               yOffset + (adornSize / 2),
                               adornSize / 2,
                               adornSize / 2,
                               Colors.Black,
                               adornOutlineThickness);

                adornOffset++;
            }

            // If in cropping mode, shade the area outside the crop rectangle
            if (EnableCropMode && !layer.CropRectangle.IsEmpty)
            {
                var cropRect = layer.CropRectangle;
                var panelWidth = SwapChainPanel.ActualWidth;
                var panelHeight = SwapChainPanel.ActualHeight;

                using (ds.CreateLayer(MaskOpacity))
                {
                    // Draw shaded rectangles outside the crop rectangle
                    ds.FillRectangle(0, 0, (float)panelWidth, (float)cropRect.Top, Colors.Black); // Top
                    ds.FillRectangle(0, (float)cropRect.Bottom, (float)panelWidth, (float)(panelHeight - cropRect.Bottom), Colors.Black); // Bottom
                    ds.FillRectangle(0, (float)cropRect.Top, (float)cropRect.Left, (float)cropRect.Height, Colors.Black); // Left
                    ds.FillRectangle((float)cropRect.Right, (float)cropRect.Top, (float)(panelWidth - cropRect.Right), (float)cropRect.Height, Colors.Black); // Right
                }

                // Draw the crop rectangle border
                ds.DrawRectangle(cropRect, _cropRectangleBrush, (float)CropRectangleThickness);
            }

            // Draw the alignment grid if enabled
            if (ShowAlignmentGrid)
            {
                var strokeWidth = (float)(AlignmentGridThickness / 3);
                EnsureAlignmentGridGeometry((float)SwapChainPanel.ActualWidth, (float)SwapChainPanel.ActualHeight);
                ds.DrawGeometry(_alignmentGridSecondaryGeometry, _alignmentGridSecondaryBrush, strokeWidth);
                ds.DrawGeometry(_alignmentGridPrimaryGeometry, _alignmentGridPrimaryBrush, strokeWidth);
            }

            SwapChainPanel.SwapChain.Present();
        }
        #endregion

        #region Event Handlers (SwapChain)
        private void SwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            SwapChainPanel?.SwapChain?.ResizeBuffers(e.NewSize);

            if (!LockScaling)
            {
                var actualWidth = SwapChainPanel?.ActualWidth ?? 0;
                var actualHeight = SwapChainPanel?.ActualHeight ?? 0;

                // Re-apply relative scale so it stays consistent with the new panel size
                var oldScale = ImageScale;
                var relative = RelativeImageScale;

                _isScaling = true;
                ImageScale = relative * (ActiveLayerInstance?.GetFitScale(actualWidth, actualHeight) ?? 1.0);
                LinearImageScale = ImageScale > 0 ? Math.Log2(ImageScale) * 10 : 0;

                // Keep the image point at the viewport center fixed:
                // the point displayed at the panel center is offset from the image center
                // by -Translation / scale (in image space), so scaling the translation by
                // the scale ratio preserves that point at the new center.
                if (oldScale > 0 && !LockTranslation)
                {
                    var scaleRatio = ImageScale / oldScale;
                    ImageTranslationX *= scaleRatio;
                    ImageTranslationY *= scaleRatio;
                }
                _isScaling = false;
            }

            ActiveLayerInstance?.UpdateTransform();

            // The view of the previous image changes with the size of the panel the way the view of the control does
            if (_previousImageLayer is { View: { } view } previousLayer)
            {
                var oldFitScale = previousLayer.GetFitScale(e.PreviousSize.Width, e.PreviousSize.Height);
                var newFitScale = previousLayer.GetFitScale(e.NewSize.Width, e.NewSize.Height);
                if (!LockScaling && oldFitScale > 0 && newFitScale > 0)
                {
                    var scaleRatio = newFitScale / oldFitScale;
                    view = view with { Scale = view.Scale * scaleRatio };
                    if (!LockTranslation)
                    {
                        view = view with
                        {
                            TranslationX = view.TranslationX * scaleRatio,
                            TranslationY = view.TranslationY * scaleRatio
                        };
                    }

                    previousLayer.View = view;
                }

                previousLayer.UpdateTransform();
            }
        }
        #endregion

        #region Event Handlers (Pointer)
        private void PresentationBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is { } layer && (layer.IsDragging || layer.IsCropping))
                return;

            ProtectedCursor = _primaryCursor;
        }

        private void PresentationBorder_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is { } layer && (layer.IsDragging || layer.IsCropping))
                return;

            _hoveredSubject = null;
            ProtectedCursor = _primaryCursor;
        }

        private void PresentationBorder_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var isWithinImage = layer.TransformedImageQuadrilateral.Contains(point.Position);
            var cropRectProximity = layer.CropRectangle.IsPointOnOrNear(point.Position, SnapDistance);

            if (point.Properties.IsLeftButtonPressed)
            {
                _autoAdvancePreviouslyActive = IsAutoAdvanceActive;
                IsAutoAdvanceActive = false;

                // Left-click occured within the image bounds while the level line tool is active,
                // so capture the pointer for drawing the line
                if (isWithinImage && BeginLevelLine(layer, point.Position))
                {
                    _isDrawingLevelLine = PresentationBorder.CapturePointer(e.Pointer);
                    return;
                }

                BeginSubjectClick(layer, point.Position, e.KeyModifiers);

                // Left-click occured on or within the crop rectangle,
                // so capture the pointer for cropping
                if (EnableCropMode && cropRectProximity != RectLocations.Outside)
                {
                    layer.IsCropping = PresentationBorder.CapturePointer(e.Pointer);
                    layer.CropRectAdjustmentLocation = cropRectProximity;
                }
                // Left-click occured within the image bounds
                else if (isWithinImage)
                {
                    // If the Control key is held down, center the image on the pointer position
                    if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
                    {
                        var centerX = SwapChainPanel.ActualWidth / 2;
                        var centerY = SwapChainPanel.ActualHeight / 2;
                        ImageTranslationX += centerX - point.Position.X;
                        ImageTranslationY += centerY - point.Position.Y;
                    }
                    // Otherwise, capture the pointer for dragging the image
                    else
                    {
                        layer.IsDragging = PresentationBorder.CapturePointer(e.Pointer);
                        ProtectedCursor = _dragCursor;
                    }
                }
            }
            else if (point.Properties.IsRightButtonPressed)
            {
                // Reset the crop rectangle to the bounding box of the image
                if (EnableCropMode && cropRectProximity != RectLocations.Outside)
                {
                    layer.CropRectangle = layer.TransformedImageQuadrilateral.BoundingBox;
                }
            }
        }

        private void PresentationBorder_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var isWithinImage = layer.TransformedImageQuadrilateral.Contains(point.Position);
            var cropRectProximity = layer.CropRectangle.IsPointOnOrNear(point.Position, SnapDistance);

            CompleteLevelLine(layer, point.Position);
            CompleteSubjectClick(layer, point.Position);
            UpdateHoveredSubject(layer, point.Position);
            SetCursor(isWithinImage, cropRectProximity);
            layer.IsDragging = false;
            layer.IsCropping = false;
            IsAutoAdvanceActive = _autoAdvancePreviouslyActive;
        }

        private void PresentationBorder_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var isWithinImage = layer.TransformedImageQuadrilateral.Contains(point.Position);
            var cropRectProximity = layer.CropRectangle.IsPointOnOrNear(point.Position, SnapDistance);

            _isDrawingLevelLine = false;
            _pressedSubject = null;
            UpdateHoveredSubject(layer, point.Position);
            SetCursor(isWithinImage, cropRectProximity);
            layer.IsDragging = false;
            layer.IsCropping = false;
            IsAutoAdvanceActive = _autoAdvancePreviouslyActive;
        }

        private void PresentationBorder_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var isWithinImage = layer.TransformedImageQuadrilateral.Contains(point.Position);
            var cropRectProximity = layer.CropRectangle.IsPointOnOrNear(point.Position, SnapDistance);

            _isDrawingLevelLine = false;
            _pressedSubject = null;
            UpdateHoveredSubject(layer, point.Position);
            SetCursor(isWithinImage, cropRectProximity);
            layer.IsDragging = false;
            layer.IsCropping = false;
            IsAutoAdvanceActive = _autoAdvancePreviouslyActive;
        }

        private void PresentationBorder_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var isWithinImage = layer.TransformedImageQuadrilateral.Contains(point.Position);
            var cropRectProximity = layer.CropRectangle.IsPointOnOrNear(point.Position, SnapDistance);
            var deltaX = point.Position.X - _previousPointerPosition.X;
            var deltaY = point.Position.Y - _previousPointerPosition.Y;

            // Extend the level line being drawn to the pointer position
            if (_isDrawingLevelLine && point.Properties.IsLeftButtonPressed)
            {
                ContinueLevelLine(layer, point.Position);
            }
            // Resize the crop rectangle if the pointer is on or near one of its edges or corners,
            // or move the crop rectangle if the pointer is inside it.
            else if (layer.IsCropping && point.Properties.IsLeftButtonPressed)
            {
                var cropRect = layer.CropRectangle;
                var imageBounds = layer.TransformedImageQuadrilateral.BoundingBox;

                switch (layer.CropRectAdjustmentLocation)
                {
                    case RectLocations.Left:
                        AdjustX();
                        AdjustWidthMinus();
                        break;
                    case RectLocations.Top:
                        AdjustY();
                        AdjustHeightMinus();
                        break;
                    case RectLocations.Bottom:
                        AdjustHeightPlus();
                        break;
                    case RectLocations.Right:
                        AdjustWidthPlus();
                        break;
                    case RectLocations.TopLeft:
                        AdjustX();
                        AdjustWidthMinus();
                        AdjustY();
                        AdjustHeightMinus();
                        break;
                    case RectLocations.TopRight:
                        AdjustWidthPlus();
                        AdjustY();
                        AdjustHeightMinus();
                        break;
                    case RectLocations.BottomRight:
                        AdjustWidthPlus();
                        AdjustHeightPlus();
                        break;
                    case RectLocations.BottomLeft:
                        AdjustX();
                        AdjustWidthMinus();
                        AdjustHeightPlus();
                        break;
                    case RectLocations.Inside:
                        AdjustX(true);
                        AdjustY(true);
                        break;
                }

                layer.CropRectangle = cropRect;

                void AdjustX(bool includeWidth = false)
                {
                    if (cropRect.X + deltaX < imageBounds.Left)
                        cropRect.X = imageBounds.Left;
                    else if (includeWidth && cropRect.X + cropRect.Width + deltaX > imageBounds.Right)
                        cropRect.X = imageBounds.Right - cropRect.Width;
                    else if (cropRect.X + deltaX > cropRect.Right - 1)
                        cropRect.X = cropRect.Right - 1;
                    else
                        cropRect.X += deltaX;
                }

                void AdjustY(bool includeHeight = false)
                {
                    if (cropRect.Y + deltaY < imageBounds.Top)
                        cropRect.Y = imageBounds.Top;
                    else if (includeHeight && cropRect.Y + cropRect.Height + deltaY > imageBounds.Bottom)
                        cropRect.Y = imageBounds.Bottom - cropRect.Height;
                    else if (cropRect.Y + deltaY > cropRect.Bottom - 1)
                        cropRect.Y = cropRect.Bottom - 1;
                    else
                        cropRect.Y += deltaY;
                }

                void AdjustWidthPlus()
                {
                    if (cropRect.Width + deltaX < 1)
                        cropRect.Width = 1;
                    else if (cropRect.Width + deltaX > imageBounds.Width)
                        cropRect.Width = imageBounds.Width;
                    else
                        cropRect.Width += deltaX;
                }

                void AdjustWidthMinus()
                {
                    if (cropRect.Width - deltaX < 1)
                        cropRect.Width = 1;
                    else if (cropRect.Width - deltaX > imageBounds.Width)
                        cropRect.Width = imageBounds.Width;
                    else
                        cropRect.Width -= deltaX;
                }

                void AdjustHeightPlus()
                {
                    if (cropRect.Height + deltaY < 1)
                        cropRect.Height = 1;
                    else if (cropRect.Height + deltaY > imageBounds.Height)
                        cropRect.Height = imageBounds.Height;
                    else
                        cropRect.Height += deltaY;
                }

                void AdjustHeightMinus()
                {
                    if (cropRect.Height - deltaY < 1)
                        cropRect.Height = 1;
                    else if (cropRect.Height - deltaY > imageBounds.Height)
                        cropRect.Height = imageBounds.Height;
                    else
                        cropRect.Height -= deltaY;
                }
            }
            // If the pointer is captured for image translation,
            // move the image by the pointer delta.
            else if (layer.IsDragging && point.Properties.IsLeftButtonPressed)
            {
                ImageTranslationX += deltaX;
                ImageTranslationY += deltaY;
            }
            // If the pointer is not captured,
            // update the cursor based on its position relative to the image and crop rectangle.
            else
            {
                UpdateHoveredSubject(layer, point.Position);
                SetCursor(isWithinImage, cropRectProximity);
            }

            _previousPointerPosition = point.Position;
        }

        private void PresentationBorder_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (ActiveLayerInstance is not { } layer || layer.IsDragging || layer.IsCropping)
                return;

            var point = e.GetCurrentPoint(PresentationBorder);
            var delta = point.Properties.MouseWheelDelta / 120.0; // Each notch of the wheel is 120 units
            var prevScaledImageSourceRect = layer.TransformedImageQuadrilateral.BoundingBox;

            // Adjust the image rotation based on the mouse wheel delta.
            // The crop rectangle is axis-aligned, so the image cannot be rotated while cropping.
            if (!EnableCropMode && e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
            {
                var magnitude = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ? 1 : RotationRate;
                ImageRotation -= delta * magnitude;
            }
            // Adjust the image scale based on the mouse wheel delta
            else if (prevScaledImageSourceRect.Contains(point.Position))
            {
                LinearImageScale += delta;

                var boundingBox = layer.TransformedImageQuadrilateral.BoundingBox;
                var widthDelta = boundingBox.Width - prevScaledImageSourceRect.Width;
                var heightDelta = boundingBox.Height - prevScaledImageSourceRect.Height;
                var pointerOffsetX = point.Position.X - prevScaledImageSourceRect.GetCenterPoint().X;
                var pointerOffsetY = point.Position.Y - prevScaledImageSourceRect.GetCenterPoint().Y;

                ImageTranslationX -= (widthDelta * (pointerOffsetX / (prevScaledImageSourceRect.Width / 2))) / 2;
                ImageTranslationY -= (heightDelta * (pointerOffsetY / (prevScaledImageSourceRect.Height / 2))) / 2;
            }

            // The image may have moved under the stationary pointer
            UpdateHoveredSubject(layer, point.Position);
        }
        #endregion

        #region Private Properties
        private ImagePresenterLayer? ActiveLayerInstance => ActiveLayer >= 0 && ActiveLayer < _layers.Count
            ? _layers[ActiveLayer]
            : null;
        #endregion

        #region Private Methods
        private void ApplyTransformPropertiesFromLayer(int layerIndex = 0)
        {
            if (layerIndex < 0 ||
                layerIndex >= _layers.Count ||
                _layers[layerIndex].ImageFile is not ImageFile imageFile)
                return;

            if (imageFile.Transform == default)
            {
                if (!LockRotation)
                    ImageRotation = 0;
                ScaleLayerToFit(layerIndex, true);
            }
            else
            {
                if (!LockScaling)
                    RelativeImageScale = imageFile.Transform.Scale;
                if (!LockRotation)
                    ImageRotation = imageFile.Transform.Rotation;
                if (!LockTranslation)
                {
                    ImageTranslationX = imageFile.Transform.TranslationX;
                    ImageTranslationY = imageFile.Transform.TranslationY;
                }
            }
        }

        /// <summary>
        /// Notes the image of the active layer, which is about to display another image, as the previous image.
        /// See <see cref="OverlayPreviousImage"/>.
        /// </summary>
        /// <param name="layer">The active layer, still as it is displayed</param>
        /// <param name="nextImage">The image that is about to be displayed</param>
        private void SetPreviousImage(ImagePresenterLayer layer, ImageFile nextImage)
        {
            // An image that is displayed again leaves the one that was displayed before it in place
            if (ReferenceEquals(layer.ImageFile, nextImage))
                return;

            if (layer.ImageFile is not { Parent: not null } previousImage || previousImage.Parent != nextImage.Parent)
            {
                _previousImageLayer = null;
                return;
            }

            _previousImageLayer = new ImagePresenterLayer(this, previousImage) { View = GetPreviousImageView(layer) };
            _previousImageLayer.UpdateTransform();
        }

        /// <summary>
        /// Works out the view that the image of the active layer is overlaid in once another image has taken its place.
        /// </summary>
        /// <remarks>
        /// This is the view the image is given when it is displayed, as it is by <see cref="ApplyTransformPropertiesFromLayer"/>:
        /// the image transform associated with it or, if it has none, fitted to the control, with whatever is locked
        /// left as it is. A view the image has only been moved to since, without the transform being saved, is not kept.
        /// </remarks>
        private SubjectFrame GetPreviousImageView(ImagePresenterLayer layer)
        {
            var view = new SubjectFrame(ImageRotation, ImageScale, ImageTranslationX, ImageTranslationY);

            // A view arranged around subjects or a level line is the one the next image starts out in,
            // so the two images only line up if the previous image stays in it
            if (IsViewTracked || layer.ImageFile is not { } imageFile)
                return view;

            var transform = imageFile.Transform;
            var hasTransform = transform != default;
            var fitScale = layer.GetFitScale(SwapChainPanel.ActualWidth, SwapChainPanel.ActualHeight);

            if (!LockScaling)
                view = view with { Scale = hasTransform ? transform.Scale * fitScale : fitScale };

            // Crop mode locks the rotation to hold it at zero, which is not the rotation the image has outside of it
            if (!LockRotation || EnableCropMode)
                view = view with { Rotation = hasTransform ? transform.Rotation : 0 };

            if (!LockTranslation)
            {
                view = view with
                {
                    TranslationX = hasTransform ? transform.TranslationX : 0,
                    TranslationY = hasTransform ? transform.TranslationY : 0
                };
            }

            return view;
        }

        /// <summary>
        /// Brings the overlay of the previous image into line with the image being displayed: whether its folder holds
        /// the two images it takes for <see cref="OverlayPreviousImage"/> to be set, whether the previous image is still
        /// one of them, and which image the cache has to hold on to.
        /// </summary>
        private void UpdatePreviousImageOverlay()
        {
            _overlayFolder = ActiveLayerInstance?.ImageFile?.Parent as ViewModelFolder;

            // An image that is no longer alongside the displayed one, such as one that was deleted, is not overlaid
            if (_previousImageLayer?.ImageFile is { } previousImage && (_overlayFolder is null || previousImage.Parent != _overlayFolder))
                _previousImageLayer = null;

            CanOverlayPreviousImage = _overlayFolder is not null && _overlayFolder.Children.OfType<ImageFile>().Skip(1).Any();

            // Clearing the property updates the cache as well
            if (OverlayPreviousImage && !CanOverlayPreviousImage)
                OverlayPreviousImage = false;
            else
                UpdatePreviousImageCache();
        }

        /// <summary>
        /// Has the cache hold on to the previous image for as long as it is overlaid, which keeps it from being released
        /// to make room for the images that are loaded ahead, and load it if it was released before it was overlaid.
        /// </summary>
        private void UpdatePreviousImageCache()
        {
            var previousImage = OverlayPreviousImage ? _previousImageLayer?.ImageFile : null;
            _bitmapCache.Companion = previousImage;

            if (previousImage is not null &&
                ActiveLayerInstance?.ImageFile is { } activeImage &&
                SwapChainPanel.SwapChain?.Device is { } device)
            {
                // Fire-and-forget by design: the current image is displayed without waiting for the previous one,
                // which is drawn once it is available, and the method handles its own errors.
                _ = LoadPreviousImageAsync(device, activeImage);
            }
        }

        private async Task LoadPreviousImageAsync(CanvasDevice device, ImageFile activeImage)
        {
            try
            {
                await _bitmapCache.LoadCompanionAsync(device, activeImage);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Loading the previous image failed: {ex}");
            }
        }

        private void SetCursor(bool isWithinImage, RectLocations cropRectProximity)
        {
            // The level line tool is active and the pointer is within the image bounds,
            // so set the cursor to the hover (cross) cursor that the line is drawn with
            if (EnableLevelLineDrawing && isWithinImage)
            {
                if (ProtectedCursor != _hoverCursor)
                    ProtectedCursor = _hoverCursor;
            }
            // Crop mode is enabled and the pointer is inside the crop rectangle,
            // so set the cursor to the drag cursor
            else if (EnableCropMode && cropRectProximity == RectLocations.Inside)
            {
                if (ProtectedCursor != _dragCursor)
                    ProtectedCursor = _dragCursor;
            }
            // Crop mode is enabled and the pointer is near the crop rectangle,
            // so set the cursor to the appropriate resize cursor
            else if (EnableCropMode && cropRectProximity != RectLocations.Outside)
            {
                switch (cropRectProximity)
                {
                    case RectLocations.Top:
                    case RectLocations.Bottom:
                        if (ProtectedCursor != _dragNSCursor)
                            ProtectedCursor = _dragNSCursor;
                        break;
                    case RectLocations.Left:
                    case RectLocations.Right:
                        if (ProtectedCursor != _dragWECursor)
                            ProtectedCursor = _dragWECursor;
                        break;
                    case RectLocations.TopLeft:
                    case RectLocations.BottomRight:
                        if (ProtectedCursor != _dragNWSECursor)
                            ProtectedCursor = _dragNWSECursor;
                        break;
                    case RectLocations.TopRight:
                    case RectLocations.BottomLeft:
                        if (ProtectedCursor != _dragNESWCursor)
                            ProtectedCursor = _dragNESWCursor;
                        break;
                }
            }
            // The pointer is over a detected subject, which can be clicked to select it,
            // so set the cursor to the primary (hand) cursor
            else if (_hoveredSubject is not null)
            {
                if (ProtectedCursor != _primaryCursor)
                    ProtectedCursor = _primaryCursor;
            }
            // The pointer is within the image bounds, where the image can be dragged and scaled,
            // so set the cursor to the hover cursor
            else if (isWithinImage)
            {
                if (ProtectedCursor != _hoverCursor)
                    ProtectedCursor = _hoverCursor;
            }
            // The pointer is outside the image bounds,
            // so set the cursor to the primary cursor
            else
            {
                if (ProtectedCursor != _primaryCursor)
                    ProtectedCursor = _primaryCursor;
            }
        }

        private void EnsureSwapChainDpi()
        {
            var dpi = PInvoke.GetDpiForWindow((HWND)App.WindowHandle);
            if (dpi == 0)
                throw new InvalidOperationException("Unable to determine display DPI");
            WindowDpi = dpi;

            if (SwapChainPanel is not null && (SwapChainPanel.SwapChain is null || Math.Abs(SwapChainPanel.SwapChain.Dpi - WindowDpi) > 0.1))
            {
                CanvasSwapChain? newSwapChain = null;
                CanvasSwapChain? oldSwapChain = SwapChainPanel.SwapChain;

                try
                {
                    newSwapChain = new CanvasSwapChain(CanvasDevice.GetSharedDevice(),
                                                       (float)Math.Max(1, SwapChainPanel.ActualWidth),
                                                       (float)Math.Max(1, SwapChainPanel.ActualHeight),
                                                       (float)WindowDpi);
                    SwapChainPanel.SwapChain = newSwapChain;
                }
                catch
                {
                    newSwapChain?.Dispose();
                    newSwapChain = null;
                    throw;
                }
                finally
                {
                    oldSwapChain?.Dispose();
                }
            }
        }

        /// <summary>
        /// Applies <see cref="CacheMemoryLimit"/> to the bitmap cache.
        /// </summary>
        private void UpdateCacheMemoryLimit()
        {
            if (CacheMemoryLimit > 0)
            {
                _bitmapCache.MemoryLimit = CacheMemoryLimit * 1048576L;
                return;
            }

            // The cache is kept within video memory, so that system memory is only used
            // if something else takes the video memory that was left free.
            // The limit is removed if the budget is not known, leaving the cache bound by its capacity alone.
            var budget = VramHelper.GetVideoMemoryInfoForPrimaryAdapter()?.BudgetBytes ?? 0;
            _videoMemoryBudgetTime = Environment.TickCount64;
            _bitmapCache.MemoryLimit = (long)(budget * AutoCacheMemoryFraction);
        }

        private void EnsureRefreshRate()
        {
            var refreshRate = DisplayHelper.GetRefreshRateForWindow(App.WindowHandle)
                ?? throw new InvalidOperationException("Unable to determine display refresh rate");
            WindowRefreshRate = refreshRate;

            var targetTimerInterval = 1000.0 / WindowRefreshRate;
            if (!_renderTimer.IsRunning || _renderTimer.Interval.TotalMilliseconds != targetTimerInterval)
            {
                _renderTimer.Interval = TimeSpan.FromMilliseconds(targetTimerInterval);
                _renderTimer.Start();
            }
        }

        /// <summary>
        /// Builds (or rebuilds) the cached rule-of-thirds grid geometry.
        /// The geometry is only regenerated when the panel size or grid thickness changes.
        /// </summary>
        /// <param name="panelWidth">Current width of the swap chain panel</param>
        /// <param name="panelHeight">Current height of the swap chain panel</param>
        private void EnsureAlignmentGridGeometry(float panelWidth, float panelHeight)
        {
            var thickness = (float)(AlignmentGridThickness / 3);
            if (_alignmentGridPrimaryGeometry is not null &&
                _alignmentGridSecondaryGeometry is not null &&
                _alignmentGridGeometrySize.Width == panelWidth &&
                _alignmentGridGeometrySize.Height == panelHeight &&
                _alignmentGridGeometryThickness == thickness)
                return;

            _alignmentGridPrimaryGeometry?.Dispose();
            _alignmentGridPrimaryGeometry = null;
            _alignmentGridSecondaryGeometry?.Dispose();
            _alignmentGridSecondaryGeometry = null;

            var device = SwapChainPanel.SwapChain.Device;
            var x1 = panelWidth / 3;
            var x2 = 2 * panelWidth / 3;
            var y1 = panelHeight / 3;
            var y2 = 2 * panelHeight / 3;

            static void AddLine(CanvasPathBuilder pb, float startX, float startY, float endX, float endY)
            {
                pb.BeginFigure(startX, startY);
                pb.AddLine(endX, endY);
                pb.EndFigure(CanvasFigureLoop.Open);
            }

            using (var pb = new CanvasPathBuilder(device))
            {
                AddLine(pb, x1, 0, x1, panelHeight);
                AddLine(pb, x2, 0, x2, panelHeight);
                AddLine(pb, 0, y1, panelWidth, y1);
                AddLine(pb, 0, y2, panelWidth, y2);
                _alignmentGridPrimaryGeometry = CanvasGeometry.CreatePath(pb);
            }

            using (var pb = new CanvasPathBuilder(device))
            {
                AddLine(pb, x1 - thickness, 0, x1 - thickness, panelHeight);
                AddLine(pb, x1 + thickness, 0, x1 + thickness, panelHeight);
                AddLine(pb, x2 - thickness, 0, x2 - thickness, panelHeight);
                AddLine(pb, x2 + thickness, 0, x2 + thickness, panelHeight);
                AddLine(pb, 0, y1 - thickness, panelWidth, y1 - thickness);
                AddLine(pb, 0, y1 + thickness, panelWidth, y1 + thickness);
                AddLine(pb, 0, y2 - thickness, panelWidth, y2 - thickness);
                AddLine(pb, 0, y2 + thickness, panelWidth, y2 + thickness);
                _alignmentGridSecondaryGeometry = CanvasGeometry.CreatePath(pb);
            }

            _alignmentGridGeometrySize = new Size(panelWidth, panelHeight);
            _alignmentGridGeometryThickness = thickness;
        }

        /// <summary>
        /// Pre-caches upcoming sibling images without blocking the caller.
        /// Reentrancy-safe: only one pre-caching pass runs at a time.
        /// The pass ends early if the cache has no room left for upcoming images.
        /// </summary>
        /// <param name="imageFile">The currently displayed image whose siblings should be pre-cached</param>
        private async Task PreCacheUpcomingImagesAsync(ImageFile imageFile)
        {
            if (Interlocked.CompareExchange(ref _isPreCaching, 1, 0) != 0)
                return;

            try
            {
                var startIndex = _mediaIndex + 1;
                for (var i = startIndex; i < startIndex + AutoCacheThreshold && i < _mediaTotal; i++)
                {
                    // Images that are already cached are passed to the cache as well,
                    // which marks them as being in use so that they are not released to make room for later ones
                    if (imageFile.Parent.Children[i] is ImageFile nextImage &&
                        await _bitmapCache.PreloadImageAsync(SwapChainPanel.SwapChain.Device, nextImage, imageFile) == false)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Pre-caching failed: {ex}");
            }
            finally
            {
                Interlocked.Exchange(ref _isPreCaching, 0);
            }
        }

        private void RegisterMessages()
        {
            var services = App.Current.Services
                ?? throw new InvalidOperationException("Services not configured");
            var messenger = services.GetService<IMessenger>()
                ?? throw new InvalidOperationException("IMessenger service is not registered");

            messenger.Register<ImagePresenterControl, ValueChangedMessage<(int dpiX, int dpiY)>>(this, (r, m) =>
            {
                r.WindowDpi = m.Value.dpiX;
            });

            messenger.Register<ImagePresenterControl, ValueChangedMessage<double?>>(this, (r, m) =>
            {
                if (m.Value is null)
                    return;

                r.WindowRefreshRate = (double)m.Value;
            });

            messenger.Register<ImagePresenterControl, PropertyChangedMessage<ViewModelElement>>(this, static async (r, m) =>
            {
                if (m.Sender != r.ViewModel || m.PropertyName != nameof(ViewModel.ActiveElement))
                    return;

                if (m.NewValue is null)
                {
                    r._mediaIndex = 0;
                    r._mediaTotal = 0;
                }
                else if (m.NewValue is ImageFile imageFile)
                {
                    // The video memory budget changes as other applications use the GPU
                    if (r.CacheMemoryLimit <= 0 && Environment.TickCount64 - r._videoMemoryBudgetTime >= VideoMemoryBudgetLifetime)
                        r.UpdateCacheMemoryLimit();

                    var isAvailable = await r._bitmapCache.LoadImageAsync(r.SwapChainPanel.SwapChain.Device, imageFile);

                    // Another image may have become active while this one was loading.
                    // It is displayed by its own handler, once it has been loaded.
                    if (!isAvailable || !ReferenceEquals(r.ViewModel.ActiveElement, imageFile))
                        return;

                    r.SetLayerToActiveImage(true);

                    r._mediaIndex = imageFile.Parent.Children.IndexOf(imageFile);
                    r._mediaTotal = imageFile.Parent.Children.Count;

                    var prevIndex = 0;
                    if (m.OldValue is ImageFile prevImage && prevImage.Parent == imageFile.Parent)
                        prevIndex = prevImage.Parent.Children.IndexOf(prevImage);

                    if (prevIndex == 0 || prevIndex < r._mediaIndex)
                    {
                        // Fire-and-forget by design: pre-caching must not delay display of the
                        // current image, and the method handles its own errors and reentrancy.
                        _ = r.PreCacheUpcomingImagesAsync(imageFile);
                    }
                }
            });

            messenger.Register<ImagePresenterControl, RemoveImageFromCacheMessage>(this, (r, m) =>
            {
                r._bitmapCache.RemoveImage(m.Path);
            });

            messenger.Register<ImagePresenterControl, CollectionChangedMessage<ViewModelElement>, string>(this, nameof(ViewModelNode.Children), (r, m) =>
            {
                if (!ReferenceEquals(m.Sender, r._overlayFolder) || r._isOverlayUpdatePending)
                    return;

                // The folder is looked at once the change to it is complete,
                // since renaming an image takes it out of its folder for a moment
                r._isOverlayUpdatePending = true;
                var isQueued = r.DispatcherQueue.TryEnqueue(() =>
                {
                    r._isOverlayUpdatePending = false;
                    r.UpdatePreviousImageOverlay();
                });

                if (!isQueued)
                    r._isOverlayUpdatePending = false;
            });

            messenger.Register<ImagePresenterControl, ImageTransformRequestMessage>(this, (r, m) =>
            {
                var translationX = r.ImageTranslationX;
                var translationY = r.ImageTranslationY;
                var rotation = r.ImageRotation;
                var scale = r.RelativeImageScale;
                m.Reply((translationX, translationY, rotation, scale));
            });
        }
        #endregion
    }
}