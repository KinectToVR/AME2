using System.ComponentModel;
using System.Numerics;
using Avalonia.Controls;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using LibMMD;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Amethyst.Controls;

public sealed partial class ReplayManagerControl : Grid, INotifyPropertyChanged
{
    private bool _listViewChangeBlock = false;
    private ReplayManager Manager => Interfacing.ReplayManager;

    public ReplayManagerControl()
    {
        InitializeComponent();
    }

    public TrackingRecording SelectedRecording { get; set; }
    public RecordingStageType RecordingStage { get; set; } = RecordingStageType.Waiting;
    public bool IsAddingNewRecording { get; set; }
    public bool IsAddingNewRecordingInverse => !IsAddingNewRecording;
    public string SelectedRecordingFilename => SelectedRecording?.FolderName ?? string.Empty;
    public bool RecordingValid => !string.IsNullOrEmpty(SelectedRecording?.Name) && AllowInteractions;
    public bool AllowInteractions => !Manager.IsWorking && !BlockInteractions;
    public double ActionButtonOpacity => IsAddingNewRecording && AllowInteractions ? 1.0 : 0.0;
    public bool BlockInteractions { get; set; }
    private Exception ServiceException { get; set; }
    public bool SelectionInvalid => SelectedRecording is null;
    public bool ShowPlayButton => !IsAddingNewRecording && !BlockInteractions;

    private bool _allowCancelButton = true;
    public bool ShowCancelButton => !AllowInteractions && _allowCancelButton;
    public double CancelButtonOpacity => ShowCancelButton ? 1.0 : 0.0;
    public bool ShowBlockedButton => !_allowCancelButton;
    public double BlockedButtonOpacity => _allowCancelButton ? 0.0 : 1.0;
    public bool ShowFolderName => !string.IsNullOrEmpty(SelectedRecordingFilename);

    public IEnumerable<TrackingRecordingBase> Recordings =>
        Manager.Recordings.Select(TrackingRecordingBase (x) => x);

    public string CancelButtonText => Interfacing.LocalizedJsonString(
        Manager.IsRecording ? "/GeneralPage/Buttons/Cancel" : "/Main/InfoBars/Playback/Stop");

    public string ActionButtonContent => Interfacing.LocalizedJsonString(
        $"/Recordings/Buttons/{(IsAddingNewRecording ? "Record" : "Play")}");

    public string[] InstructionsText
    {
        get
        {
            return RecordingStage switch
            {
                RecordingStageType.Transform => ["Capturing playspace orientation...", "Please don't move your headset"],
                RecordingStageType.Recording => ["Time to bust some moves!", "Stand still when you're finished"],
                RecordingStageType.Finished => ["Finished recording the replay!", "Processing the tracking data..."],
                RecordingStageType.Cancelled => ["The recording was cancelled", "Cleaning up the mess..."],
                RecordingStageType.Exception => ["Couldn't finish the recording!", ServiceException.Message],
                _ => ["Choose a name for your replay", "and press 'Record' to start recording"] // TODO
            };
        }
    }

    public string SelectedRecordingName
    {
        get => IsAddingNewRecording && SelectedRecording is not null ?
            SelectedRecording?.Name :
            SelectedRecording?.Name ?? Interfacing
                .LocalizedJsonString("/Recordings/Title/NoSelection");
        set
        {
            if (!IsAddingNewRecording || SelectedRecording is null) return;
            SelectedRecording.Name = value;
            OnPropertyChanged();
        }
    }

    private void ReplayManagerControl_OnLoaded(object sender, RoutedEventArgs routedEventArgs)
    {
        if (!AllowInteractions) return;
        ReloadRecordings();
    }

    private void ReloadRecordings()
    {
        SelectedRecording = null;
        IsAddingNewRecording = !Manager.Recordings.Any();
        if (IsAddingNewRecording)
            SelectedRecording = new TrackingRecording();

        RecordingsListView.SelectionMode = SelectionMode.Toggle;
        RecordingsListView.SelectionMode = SelectionMode.Single;

        OnPropertyChanged();
    }

    private async void RecordingsListView_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox view || _listViewChangeBlock) return;
        if (e.AddedItems.Count < 1 || e.AddedItems[0] is not TrackingRecordingBase recordingBase)
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Focus);
            return; // Give up now...
        }

        var recording = Manager.Recordings
            .FirstOrDefault(x => x.Name == recordingBase.Name);

        var shouldAnimate = SelectedRecording != recording;
        SelectedRecording = recording;
        IsAddingNewRecording = false;
        OnPropertyChanged();

        if (!shouldAnimate) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private async void NewRecordingItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (!RecordingsListView.IsLoaded) return;

        RecordingsListView.SelectionMode = SelectionMode.Toggle;
        RecordingsListView.SelectionMode = SelectionMode.Single;

        SelectedRecording = new TrackingRecording();
        IsAddingNewRecording = true;
        RecordingStage = RecordingStageType.Waiting;

        PointCaptureStabilityBorder.BorderThickness = new Thickness(4.0);
        PointCaptureStabilityBorder.BorderBrush =
            this.TryFindResource("TextFillColorPrimaryBrush", ActualThemeVariant, out var result1) ?
                (result1 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                new SolidColorBrush(Colors.HotPink);

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        OnPropertyChanged();
    }

    private async void ExportRecording_OnClick(object sender, RoutedEventArgs e)
    {
        if (SelectedRecording is null) return;

        var file = await Shared.Main.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save VMD file",
            SuggestedStartLocation = await Shared.Main.Window.StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Documents),
            FileTypeChoices = [new FilePickerFileType("Vocaloid Motion Data files") { Patterns = ["*.vmd"] }],
            SuggestedFileName = SelectedRecording.Name
        });

        if (file != null)
        {
            try
            {
                VmdParser.Save(SelectedRecording.Motion, file.Path.AbsolutePath);
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
        }

        RecordingPlayButton.Flyout?.Hide();
    }

    private async void RemoveRecording_OnClick(object sender, RoutedEventArgs e)
    {
        if (SelectedRecording is null) return;

        try
        {
            Directory.Delete(Path.Join((await Interfacing.LocalFolder.CreateFolderAsync("Recordings"))?
                .Path.AbsolutePath, SelectedRecording.FolderName), true);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        Manager.Recordings.RemoveAll(x => x.FolderName == SelectedRecording.FolderName);
        await Manager.WriteSavedRecordings();

        SelectedRecording = null;
        RecordingPlayButton.Flyout?.Hide();

        OnPropertyChanged();
    }

    private void RecordingPlayButton_OnClick(object o, RoutedEventArgs routedEventArgs)
    {
        if (SelectedRecording is null) return;

        // ReSharper disable once AsyncVoidLambda
        Dispatcher.UIThread.Post(async () =>
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

            BlockInteractions = true;
            _allowCancelButton = false;
            OnPropertyChanged();

            try
            {
                _ = Task.Run(async () => await Manager.Play(SelectedRecording));

                await Task.Delay(100); // Wait for the token
                while (Manager.IsWorking)
                {
                    // Block the button while loading data
                    _allowCancelButton = Manager.IsPlaying;

                    OnPropertyChanged();
                    await Task.Delay(500);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }

            BlockInteractions = false;
            OnPropertyChanged();
        });
    }

    private void ImportRecordingItem_OnClick(object sender, RoutedEventArgs e)
    {
        throw new NotImplementedException();
    }

    private void StartRecordingButton_OnClick(object sender, RoutedEventArgs e)
    {
        // ReSharper disable once AsyncVoidLambda
        Dispatcher.UIThread.Post(async () =>
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
            BlockInteractions = true;
            RecordingStage = RecordingStageType.Transform;

            var playspaceRotation = new Quaternion();
            Exception exception = null;

            OnPropertyChanged();

            // Stage 1 - Capture the headset orientation
            try
            {
                var signaledStabilityOnce = false;
                var moveController = new JointStabilityDetector();

                _preCancellationRequested = false;
                while (!_preCancellationRequested)
                {
                    var neutralBrush = this.TryFindResource("TextFillColorPrimaryBrush", ActualThemeVariant, out var result1) ?
                        (result1 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                        new SolidColorBrush(Colors.HotPink);
                    var accentBrush = this.TryFindResource("SystemFillColorAttentionBrush", ActualThemeVariant, out var result5) ?
                        (result5 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                        new SolidColorBrush(Colors.HotPink);
                    var stability = moveController.Update(
                        AppPlugins.CurrentServiceEndpoint.HeadsetPose?.Orientation.EulerAngles() ?? Vector3.Zero);

                    PointCaptureStabilityBorder.BorderThickness = new Thickness(
                        stability.Map(0.0, 0.9, 4.0, 20.0));
                    PointCaptureStabilityBorder.BorderBrush = neutralBrush
                        .Blend(accentBrush, stability); // Make the border more colorful too

                    switch (stability)
                    {
                        case > 0.9 when !signaledStabilityOnce:
                            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                            signaledStabilityOnce = true;
                            break;
                        case < 0.3 when signaledStabilityOnce:
                            signaledStabilityOnce = false;
                            break;
                    }

                    if (stability > 0.95)
                    {
                        playspaceRotation = Quaternion.Inverse(AppPlugins
                            .CurrentServiceEndpoint.HeadsetPose?.Orientation ?? Quaternion.Identity);

                        break;
                    }

                    await Task.Delay(100);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                exception = ex;
                goto post;
            }

            if (_preCancellationRequested)
            {
                RecordingStage = RecordingStageType.Cancelled;
                goto post;
            }

            // Stage 2 - Start the actual recording
            RecordingStage = RecordingStageType.Recording;
            OnPropertyChanged();

            try
            {
                var handle = Task.Run(async () => await Manager.Record(SelectedRecording, playspaceRotation));

                var signaledStabilityOnce = false;
                var moveController = new JointStabilityDetector();

                await Task.Delay(100); // Wait for the token
                while (!_preCancellationRequested && Manager.IsRecording)
                {
                    var neutralBrush = this.TryFindResource("TextFillColorPrimaryBrush", ActualThemeVariant, out var result1) ?
                        (result1 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                        new SolidColorBrush(Colors.HotPink);
                    var accentBrush = this.TryFindResource("SystemFillColorAttentionBrush", ActualThemeVariant, out var result5) ?
                        (result5 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                        new SolidColorBrush(Colors.HotPink);
                    var stability = moveController.Update(AppData.Settings
                        .TrackersVector.Aggregate(Vector3.Zero, (acc, x) => acc + x.Position));

                    try
                    {
                        PointCaptureStabilityBorder.BorderThickness = new Thickness(
                            stability.Map(0.0, 0.9, 4.0, 20.0));
                        PointCaptureStabilityBorder.BorderBrush = neutralBrush
                            .Blend(accentBrush, stability); // Make the border more colorful too
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex);
                    }

                    switch (stability)
                    {
                        case > 0.9 when !signaledStabilityOnce:
                            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                            signaledStabilityOnce = true;
                            break;
                        case < 0.3 when signaledStabilityOnce:
                            signaledStabilityOnce = false;
                            break;
                    }

                    if (stability > 0.95)
                    {
                        Manager.Stop();
                        break;
                    }

                    await Task.Delay(100);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                exception = ex;
            }

            // Stage 3 - Show post information
            post:

            ServiceException = exception;

            if (RecordingStage is not RecordingStageType.Cancelled)
                RecordingStage = exception is null ? RecordingStageType.Finished : RecordingStageType.Exception;

            AppSounds.PlayAppSound(RecordingStage is RecordingStageType.Finished ?
                AppSounds.AppSoundType.CalibrationComplete :
                AppSounds.AppSoundType.CalibrationAborted);

            // Bring back the standard stability border (optional)
            PointCaptureStabilityBorder.BorderThickness = new Thickness(RecordingStage is RecordingStageType.Finished ? 20 : 4);
            PointCaptureStabilityBorder.BorderBrush = this.TryFindResource(RecordingStage is RecordingStageType.Finished ?
                "SystemFillColorAttentionBrush" :
                "SystemFillColorCriticalBrush", ActualThemeVariant, out var result2) ?
                (result2 as SolidColorBrush) ?? new SolidColorBrush(Colors.Aqua) :
                new SolidColorBrush(Colors.HotPink);

            OnPropertyChanged();
            await Task.Delay(1500);

            RecordingStage = RecordingStageType.Waiting;
            BlockInteractions = false;
            IsAddingNewRecording = false;

            OnPropertyChanged();
            ReloadRecordings();

            if (RecordingsListView.Items.Any())
                RecordingsListView.SelectedItem = RecordingsListView.Items.Last();
        });
    }

    public new event PropertyChangedEventHandler PropertyChanged;

    private void OnPropertyChanged(string propertyName = null)
    {
        try
        {
            _listViewChangeBlock = true;
            var itemBackup = RecordingsListView.SelectedItem;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

            if (RecordingsListView.Items.Contains(itemBackup))
                RecordingsListView.SelectedItem = itemBackup;
            _listViewChangeBlock = false;
        }
        catch (Exception)
        {
            // ignored
        }
    }

    private bool _preCancellationRequested = false;

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        _preCancellationRequested = true;

        if (Manager.IsRecording)
            Manager.Stop();
        else
            Manager.Cancel();

        OnPropertyChanged();
    }

    private void FolderName_OnTapped(object sender, RoutedEventArgs routedEventArgs)
    {
        ISystemShell.Instance.OpenFolderAndSelectItem(Path.Join(Interfacing
            .GetAppDataFilePath(""), "Recordings", SelectedRecording.FolderName));
    }
}

public enum RecordingStageType
{
    Waiting, // 'Press record'
    Transform, // Run stability
    Recording, // End stability
    Finished, // Post message
    Cancelled,
    Exception
}

public static class QuaternionExtensions
{
    public static float ComputeXAngle(this Quaternion q)
    {
        return MathF.Atan2(2 * (q.W * q.X + q.Y * q.Z), 1 - 2 * (q.X * q.X + q.Y * q.Y));
    }

    public static float ComputeYAngle(this Quaternion q)
    {
        var sin = 2 * (q.W * q.Y - q.Z * q.X);
        if (MathF.Abs(sin) >= 1)
            return MathF.PI / 2.0f * MathF.Sign(sin);

        return MathF.Asin(sin);
    }

    public static float ComputeZAngle(this Quaternion q)
    {
        return MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z));
    }

    public static Vector3 EulerAngles(this Quaternion q)
    {
        return new Vector3(ComputeXAngle(q), ComputeYAngle(q), ComputeZAngle(q));
    }
}
