using CommuteCast.Core;
using CommuteCast.Infrastructure;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CommuteCast.Desktop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(name); return true;
    }
}
public sealed record PronunciationOption<T>(T Value, string Label);
public sealed class AsyncCommand(Func<object?, Task> execute, Action<Exception> failure) : ICommand
{
    private bool running;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !running;
    public async void Execute(object? parameter)
    {
        if (running) return;
        running = true; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        try { await execute(parameter); }
        catch (Exception error) { AppLogging.Failure("DesktopCommand", error); failure(error); }
        finally { running = false; CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
    }
}
public sealed class JobView(Job job, Workspace workspace, bool paused = false) : Observable
{
    public Job Job { get; private set; } = job;
    private bool queuePaused = paused;
    public void Update(Job snapshot, bool paused)
    {
        Job = snapshot; queuePaused = paused; AudioSummary = DescribeAudio(snapshot, workspace);
        Raise(null);
    }
    public string Id => Job.Id;
    public string Title => Job.Title;
    public bool HasGenerationPrompt => !string.IsNullOrWhiteSpace(Job.GenerationPrompt);
    public string GenerationPromptStatus => HasGenerationPrompt ? "Saved generation prompt available" : "No generation prompt saved for this narration. Attach the prompt you used to generate its script.";
    public bool CanCreateVersion => VersionDraftUnavailableReason(Job) is null;
    public string CreateVersionHint => VersionDraftUnavailableReason(Job) ?? "Open the saved script and choose speech settings for a separate MP3.";
    internal static string? VersionDraftUnavailableReason(Job job) => job.DeletionRequested || job.Stage == JobStage.Deleting
        ? "This narration is pending removal."
        : string.IsNullOrWhiteSpace(job.Source) ? "This narration has no saved script." : null;
    public bool HasOriginalVersion => Job.Version is not null;
    public string VersionSummary => Job.Version is { } version
        ? $"Version {version.Number} of {version.BaseTitle} · " + (Job.Hash(Job.Source) == version.ParentSourceHash ? "script unchanged from parent" : "script edited from parent")
        : "Original narration";
    public string Submitted => Job.CreatedUtc.ToLocalTime().ToString("MMM d, yyyy · h:mm tt zzz");
    private JobProgress Presentation => JobProgress.Describe(Job, queuePaused);
    public string Status => IsWorking && Job.Activity.Read().Waiting && !Job.CancellationRequested ? "Waiting · processing will continue automatically" : Presentation.Status;
    public string Guidance => Presentation.Guidance;
    public bool IsWorking => Presentation.IsWorking;
    public bool NeedsAttention => Presentation.NeedsAttention;
    public bool CanResume => (Job.Stage is JobStage.Failed or JobStage.Cancelled) && !Job.ExportCommitted && !Job.DeletionRequested;
    public bool CanOpenFolder => !Job.DeletionRequested && (Job.ExportCommitted || Job.FinalHash.Length > 0);
    public bool ShowProcessingDetails => Job.Stage != JobStage.Exported || !Job.ExportCommitted;
    public bool ShowCloudSync => !ShowProcessingDetails && !Job.DeletionRequested;
    public CloudSyncState SyncState { get; private set; }
    public bool IsCloudSynced => SyncState == CloudSyncState.InSync;
    public string CloudSyncSymbol => SyncState switch { CloudSyncState.InSync => "✓", CloudSyncState.NotInSync => "…", CloudSyncState.Missing => "!", _ => "?" };
    private string CloudSyncSummary => SyncState switch
    {
        CloudSyncState.InSync => "Windows reports this MP3 is synced with the cloud. Other files in the folder are not checked.",
        CloudSyncState.NotInSync => "This MP3 is not yet marked as synced. Check your sync app for progress or errors.",
        CloudSyncState.Missing => "The exported MP3 is missing or moved. History is preserved.",
        _ => "MP3 sync status is unavailable. Check your sync app."
    };
    public string CloudSyncDescription => CloudSyncSummary + " Click to open its recorded folder.";
    public void RefreshCloudSync(CloudSyncState state)
    {
        SyncState = state; Raise(nameof(SyncState)); Raise(nameof(IsCloudSynced));
        Raise(nameof(CloudSyncSymbol)); Raise(nameof(CloudSyncDescription)); Raise(nameof(Delivery));
    }
    public string AudioSummary { get; private set; } = DescribeAudio(job, workspace);
    private static string DescribeAudio(Job job, Workspace workspace)
    {
        if (!job.ExportCommitted && job.FinalHash.Length == 0) return "";
        var duration = double.IsFinite(job.DurationSeconds) && job.DurationSeconds > 0
            ? "Audio length " + Clock((long)(job.DurationSeconds * 1000)) : "Audio length unavailable";
        var size = "File size unavailable";
        try
        {
            var file = job.ExportCommitted
                ? job.ExportName.Length > 0 && Path.GetFileName(job.ExportName) == job.ExportName ? Path.Combine(job.Destination, job.ExportName) : null
                : workspace.FinalPath(job);
            if (file is not null && new FileInfo(file) is { Exists: true } info)
            {
                var bytes = info.Length;
                size = bytes >= 1_000_000_000 ? $"{bytes / 1_000_000_000.0:0.##} GB"
                    : bytes >= 1_000_000 ? $"{bytes / 1_000_000.0:0.##} MB"
                    : bytes >= 1_000 ? $"{bytes / 1_000.0:0.##} KB" : $"{bytes:N0} bytes";
                size = "MP3 size " + size;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { /* A missing or inaccessible MP3 must not prevent the library from displaying. */ }
        return duration + " · " + size;
    }
    public string RecoveryInstructions => JobRecovery.Instructions(Job);
    public bool HasRecoveryInstructions => RecoveryInstructions.Length > 0;
    public bool NeedsSpeechCheck => Job.Stage == JobStage.Failed && (Job.FailedStage is JobStage.WaitingForService or JobStage.Synthesizing || Job.FailureCategory is FailureCategory.ServiceConnection or FailureCategory.ServiceContract or FailureCategory.Prerequisite);
    public string CopyableDetails => string.Join("\n\n", new[] { Title, $"Job ID: {Id}\nSubmitted: {Submitted}", Status, AudioSummary, ActivityNotice, TimingSummary, Guidance, Details, Delivery,
        Error.Length > 0 ? "Error\n" + Error : "", HasRecoveryInstructions ? "How to fix\n" + RecoveryInstructions : "" }.Where(s => s.Length > 0));
    private JobRunTiming? CurrentTiming
    {
        get
        {
            var live = Job.Activity.Read();
            return live.Running || live.Timing.ProcessingMilliseconds > 0 || live.Timing.AssemblyMilliseconds is not null ? live.Timing : Job.RunTiming;
        }
    }
    public double Progress => Job.Stage == JobStage.Assembling ? CurrentTiming?.JoinedSegments ?? 0 : Job.CompletedSpeechChunkCount;
    public double ChunkTotal => Math.Max(1, Job.SpeechChunkCount);
    public string ProgressSummary => Job.Stage == JobStage.Assembling
        ? $"{CurrentTiming?.JoinedSegments ?? 0} of {Job.SpeechChunkCount} segments joined · MP3 assembly"
        : $"{Job.CompletedSpeechChunkCount} of {Job.SpeechChunkCount} segments completed and validated";
    public string ActivityNotice => IsWorking && Job.Activity.Read().Notice is { Length: > 0 } notice ? notice : Job.Stage switch
    {
        JobStage.Failed => "Stopped. Completed segments are retained for retry.",
        JobStage.Cancelled => "Cancelled. Saved segments remain available.",
        JobStage.Queued => queuePaused ? "Queue paused · choose Resume queue" : "Waiting for its turn in the queue",
        _ => Guidance
    };
    public string FailureSummary => NeedsAttention ? "Processing stopped. Open details for the cause and recovery steps." : "";
    public string TimingSummary
    {
        get
        {
            var live = Job.Activity.Read();
            var timing = live.Running || live.Timing.ProcessingMilliseconds > 0 ? live.Timing : Job.RunTiming;
            if (timing is null) return "Processing time starts when this narration begins.";
            var remaining = Job.Stage == JobStage.Synthesizing && live.Running && !Job.CancellationRequested
                ? timing.EstimatedRemainingMilliseconds is { } estimate
                    ? $" · Estimated narration remaining {Clock(estimate)}"
                    : " · Estimating remaining time after the first segment"
                : "";
            var assembly = timing.AssemblyMilliseconds is { } assemblyTime ? $" · MP3 assembly time {Clock(assemblyTime)}" : "";
            return $"Processing time {Clock(timing.ProcessingMilliseconds)}" + remaining + assembly + (timing.SegmentNumber is { } segment ? $" · Segment {segment}: {Clock(timing.SegmentMilliseconds)}" : "");
        }
    }
    private static string Clock(long milliseconds)
    {
        var elapsed = TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 0, TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond / 2));
        return $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }
    public void RefreshActivity()
    {
        Raise(nameof(Status)); Raise(nameof(ActivityNotice)); Raise(nameof(TimingSummary));
        Raise(nameof(Progress)); Raise(nameof(ProgressSummary)); Raise(nameof(ChunkTotal));
        Raise(nameof(IsWorking)); Raise(nameof(NeedsAttention)); Raise(nameof(FailureSummary));
        Raise(nameof(CanResume));
        Raise(nameof(CanOpenFolder));
        Raise(nameof(ShowProcessingDetails));
        Raise(nameof(ShowCloudSync));
    }
    public string TechnicalDetails => $"{Job.Settings.Engine} · {Job.Settings.Voice}\n{Job.Settings.Speed:0.00}× pace · {Job.Source.Length:N0} source characters\n" + (Job.Settings.Profile is { } p ? $"{p.Language} · {p.Numbers} · {p.Acronyms} · {p.Dates}" : "Legacy literal pronunciation") + (Job.FailedStage is { } stage ? $"\nStopped during: {stage}" : "")
        + (Job.Settings.Speech is { } speech ? $"\nHosted model: {speech.Model}" : "")
        + (Job.Episode is { } episode ? "\n" + episode.Format.Name + "\n" + string.Join("\n", episode.Speakers.Select(s => $"{s.Name} ({s.Role}): {s.Voice} · {s.Speed:0.00}×")) : "")
        + (Job.SpeechAttempts is { Count: > 0 } attempts ? $"\nHosted requests: {attempts.Count} · uncertain: {attempts.Count(a => a.State is "uncertain" or "started")}. Provider charges may apply.\n" + string.Join("\n", attempts.TakeLast(10).Select(a => $"{a.StartedUtc:MMM d HH:mm} · block {a.UnitIndex + 1} · {a.State} · request {a.RequestId ?? "ID unavailable"}")) : "");
    public string Details => VersionSummary + (Job.Version is { } version ? $"\nOriginal job ID: {version.RootJobId}\nParent job ID: {version.ParentJobId}" : "") + "\n" + TechnicalDetails + $"\n{Job.CompletedSpeechChunkCount}/{Job.SpeechChunkCount} validated chunks" + (Job.DurationSeconds > 0 ? "\n" + TimeSpan.FromSeconds(Job.DurationSeconds).ToString(@"hh\:mm\:ss") + " audio" : "");
    public string Error => string.Join(Environment.NewLine, new[] { Job.Error,
        string.IsNullOrWhiteSpace(Job.ExportNotice) || Job.Error.Contains(Job.ExportNotice, StringComparison.Ordinal) ? "" : Job.ExportNotice,
        Job.PrivateStorageNotice }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string Delivery => Job.Stage == JobStage.Exported
        ? CloudSyncSummary
        : File.Exists(workspace.FinalPath(Job)) && Job.FinalHash.Length > 0 ? "Generated audio is saved privately on this laptop. It has not been exported." : "Audio is generated privately on this laptop before publication.";
}

public sealed partial class MainViewModel : Observable, IAsyncDisposable
{
    public Workspace Workspace { get; }
    private readonly AppSettings settings;
    private readonly SpeechProviderService provider;
    private readonly ISetupRuntime setupRuntime;
    private readonly DispatcherTimer progressTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer syncTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
    private bool checkingSync;
    private readonly ExportPublisher publisher;
    private readonly QueueCoordinator queue;
    private readonly SqliteJobStore store;
    private readonly DraftStore drafts;
    private readonly MediaPlayer player = new();
    public PlaybackController Playback { get; }
    private readonly AuditionGenerator auditions;
    private readonly SemaphoreSlim auditionCleanup = new(1);
    private CancellationTokenSource? activeAudition;
    private AuditionAudio? auditionAudio;
    private long auditionGeneration;
    private string selectionSource = "";
    private int selectionStart, selectionLength;
    private readonly CancellationTokenSource shutdown = new();
    private CancellationTokenSource? draftSave;
    private readonly SemaphoreSlim draftGate = new(1);
    private readonly OperationLifetime operations = new();
    private Task? disposal;
    private string page = "library", source = "", draftTitle = "", statusMessage = "Loading your listening library…", serviceStatus = "Checking local speech…";
    private string providerDetails = "", encoderVersion = "Not checked";
    private string operationError = "", speechError = "", speechErrorEngine = "";
    private (string Heading, string Message)? dismissedAttention;
    private string checkedJobId = "", selectedSpeechResult = "";
    private string setupDetails = "Setup has not been checked. This inspection does not start or change speech services.";
    private string speechRepairDetails = "Start / repair checks both engines, starts stopped services, recreates missing services from the pinned local image and reconciles stale image references from verified idle services. Results explain any remaining setup steps. Saved narrations remain available for explicit resume.";
    private string storageSummary = "Usage has not been measured.";
    private bool loading = true, queueLoaded, draftLoadFailed, draftDirty;
    private JobView? selectedJob;
    public ObservableCollection<JobView> Jobs { get; } = [];
    public ObservableCollection<JobView> LibraryJobs { get; } = [];
    private string librarySearch = "";
    private LibraryFilter libraryFilter;
    private LibrarySort librarySort;
    public string LibrarySearch { get => librarySearch; set { if (Set(ref librarySearch, value)) RefreshLibrary(); } }
    public LibraryFilter LibraryFilter { get => libraryFilter; set { if (Set(ref libraryFilter, value)) RefreshLibrary(); } }
    public LibrarySort LibrarySort { get => librarySort; set { if (Set(ref librarySort, value)) RefreshLibrary(); } }
    public LibraryFilter[] LibraryFilters { get; } = Enum.GetValues<LibraryFilter>();
    public PronunciationOption<LibrarySort>[] LibrarySorts { get; } =
    [new(LibrarySort.QueueThenNewest, "Queue, then newest"), new(LibrarySort.Newest, "Newest first"), new(LibrarySort.Oldest, "Oldest first"),
        new(LibrarySort.Title, "Title A–Z"), new(LibrarySort.Shortest, "Shortest first"), new(LibrarySort.Longest, "Longest first")];
    public string LibraryResultSummary => $"Showing {LibraryJobs.Count} of {Jobs.Count} narrations";
    public ObservableCollection<SpeechVoiceChoice> Voices { get; private set; } = [];
    private readonly NarrationPreferences narrationPreferences;
    private readonly OneDriveFolders? previousPersonalFolders;
    public string[] Engines { get; } = SpeechProviders.All.Select(p => p.Id).ToArray();
    public event Action? DraftQueued;
    public string PageHeading => page switch { "library" => "Your listening library", "settings" => "Settle in. Set it up.", "admin" => "Admin", "codex" => "Write something worth hearing.", "prompt" => "Start with a good question.", _ => "Make time to listen." };
    public bool IsCompose => page == "compose";
    public bool IsLibrary => page == "library";
    public bool IsSettings => page == "settings";
    public bool IsAdmin => page == "admin";
    public IReadOnlyList<FolderLocation> AdminFolders => OneDriveFolders.Describe(settings.RemoteQueue?.Folder,
        settings.Destination, Workspace.Root, AppLogging.DefaultDirectory);
    public bool IsCodex => page == "codex";
    public string Source
    {
        get => source;
        set
        {
            if (!Set(ref source, value)) return;
            Raise(nameof(CharacterCount)); Raise(nameof(HostedEstimate)); PodcastChanged();
            ScheduleEstimate();
            if (DraftTitle.Length == 0 && source.Length > 0) DraftTitle = TextPreparation.SuggestTitle(source[..Math.Min(source.Length, TextPreparation.MaximumCharacters)]);
            ScheduleDraftSave();
        }
    }
    public string DraftTitle { get => draftTitle; set { if (Set(ref draftTitle, value)) ScheduleDraftSave(); } }
    public string CharacterCount => $"{source.Length:N0} / {TextPreparation.MaximumCharacters:N0} characters";
    public bool HasAuditionSelection => selectionLength is > 0 and <= AuditionRequest.MaximumCharacters;
    public string AuditionSelectionSummary => selectionLength == 0 ? "Select a short passage in your text to hear it."
        : selectionLength > AuditionRequest.MaximumCharacters ? $"{selectionLength:N0} selected. Shorten the selection to {AuditionRequest.MaximumCharacters} characters."
        : $"{selectionLength:N0} selected · prepared as a short local sample";
    public void UpdateAuditionSelection(string text, int start, int length)
    {
        selectionSource = text; selectionStart = start; selectionLength = length;
        Raise(nameof(HasAuditionSelection)); Raise(nameof(AuditionSelectionSummary));
    }
    public string Engine { get => settings.Engine; set { if (settings.Engine == value || value is null) return; narrationPreferences.SelectEngine(value); RefreshVoiceChoices(); Raise(); Raise(nameof(Voice)); RaiseProfile(); RaiseNarrationChoices(); ProviderChanged(); ServiceStatus = "Refreshing " + value + " voices…"; if (!loading) _ = RefreshChangedEngineAsync(value); } }
    public string Voice { get => settings.Voice; set { if (value is not null && settings.Voice != value) { settings.Voice = value; Raise(); RaiseLocalVoice(); RaiseNarrationChoices(); } } }
    public double Speed { get => settings.Speed; set { settings.Speed = Math.Round(value, 2); Raise(); Raise(nameof(SpeedLabel)); RaiseNarrationChoices(); } }
    public string SpeedLabel => $"{Speed:0.00}×";
    public bool UsingNarrationDefaults => narrationPreferences.UsingDefaults;
    public string NarrationChoiceStatus => UsingNarrationDefaults ? "Using your saved defaults" : "Custom choices for this MP3";
    public string NarrationChoiceSummary => $"{SpeechVoiceCatalog.Describe(Engine, Voice).DisplayName} · {Speed:0.00}× pace";
    public string NarrationDefaultsSummary => $"{SpeechProviders.Get(narrationPreferences.Defaults.Engine).Name} · {SpeechVoiceCatalog.Describe(narrationPreferences.Defaults.Engine, narrationPreferences.Defaults.Voice).DisplayName} · {narrationPreferences.Defaults.Speed:0.00}× pace";
    public string VoiceLibrarySummary => settings.Providers.TryGetValue(Engine, out var info) && info.State == "ready" && (!IsHosted || info.Fingerprint == CurrentSpeech.Identity(Engine)) ? $"{info.Voices.Length} voices · choose one and play a sample" : "Refresh voices to check availability for this provider and model.";
    private void RaiseNarrationChoices() { Raise(nameof(UsingNarrationDefaults)); Raise(nameof(NarrationChoiceStatus)); Raise(nameof(NarrationChoiceSummary)); Raise(nameof(NarrationDefaultsSummary)); ScheduleEstimate(); if (PodcastMode) PodcastChanged(); if (draftVersion is not null) ScheduleDraftSave(); }
    public bool ExcludeCode { get => settings.ExcludeCode; set { settings.ExcludeCode = value; Raise(); RaiseNarrationChoices(); } }
    public string Pronunciation { get => settings.Pronunciation; set { settings.Pronunciation = value; Raise(); RaiseNarrationChoices(); } }
    public PronunciationOption<NumberReading>[] NumberOptions { get; } = [new(NumberReading.AsWritten, "Keep numbers as written"), new(NumberReading.LiteralDigits, "Read each digit and symbol"), new(NumberReading.NumberWords, "Read integer and decimal values"), new(NumberReading.ScientificWords, "Read values and scientific exponents")];
    public PronunciationOption<AcronymReading>[] AcronymOptions { get; } = [new(AcronymReading.AsWritten, "Keep uppercase words as written"), new(AcronymReading.SpellUppercaseWords, "Spell uppercase words (2–32 letters)")];
    public PronunciationOption<DateReading>[] DateOptions { get; } = [new(DateReading.NoCalendarInterpretation, "No calendar interpretation"), new(DateReading.IsoYearMonthDay, "ISO dates: yyyy-MM-dd"), new(DateReading.MonthDayYear, "Month/day/year: M/d/yyyy"), new(DateReading.DayMonthYear, "Day/month/year: d/M/yyyy")];
    private PronunciationProfile Profile => settings.PronunciationProfile ?? new();
    public NumberReading NumberStyle { get => Profile.Numbers; set { settings.PronunciationProfile = Profile with { Numbers = value }; RaiseProfile(); } }
    public AcronymReading AcronymStyle { get => Profile.Acronyms; set { settings.PronunciationProfile = Profile with { Acronyms = value }; RaiseProfile(); } }
    public DateReading DateStyle { get => Profile.Dates; set { settings.PronunciationProfile = Profile with { Dates = value }; RaiseProfile(); } }
    public bool PronunciationSupported { get { try { Profile.Validate(Engine); return true; } catch (ArgumentException) { return false; } } }
    public bool PronunciationUnsupported => !PronunciationSupported;
    public string PronunciationCapability => PronunciationSupported
        ? "English preparation for the selected provider. Dictionary entries take priority. No acronym meanings are guessed. Preview the complete script and exact changes before queueing."
        : "This engine, language or saved profile version is unsupported. Choose Kokoro or Piper and reset to the supported English profile for a new narration.";
    public string ProfileSummary => PronunciationSupported ? $"English · {NumberOptions.First(o => o.Value == NumberStyle).Label}\n{AcronymOptions.First(o => o.Value == AcronymStyle).Label} · {DateOptions.First(o => o.Value == DateStyle).Label}" : PronunciationCapability;
    private void RaiseProfile() { Raise(nameof(NumberStyle)); Raise(nameof(AcronymStyle)); Raise(nameof(DateStyle)); Raise(nameof(PronunciationSupported)); Raise(nameof(PronunciationUnsupported)); Raise(nameof(PronunciationCapability)); Raise(nameof(ProfileSummary)); RaiseNarrationChoices(); }
    private PronunciationProfile CaptureProfile() { var profile = Profile; profile.Validate(Engine); return profile; }
    public string Ffmpeg { get => settings.Ffmpeg; set { settings.Ffmpeg = value; Raise(); } }
    public string Ffprobe { get => settings.Ffprobe; set { settings.Ffprobe = value; Raise(); } }
    private bool DestinationNeedsConfirmation => OneDriveFolders.NeedsConfirmation(settings.Destination,
        settings.ConfirmedDestination, settings.UnconfirmedDestination);
    public string DestinationDisplay => settings.Destination.Length == 0 ? "Choose an MP3 output folder" : DestinationNeedsConfirmation
        ? settings.Destination + " · Choose folder to confirm before creating an MP3."
        : settings.Destination;
    public string StorageDetails => $"Private data: {Workspace.Root}\n{storageSummary}\nSource, history, finished MP3s, active artifacts and retryable chunks are retained. Delete narrations to remove those files. Local migration backups and recovered draft copies are retained separately.";
    public int CacheQuotaMiB { get => settings.CacheQuotaMiB; set { settings.CacheQuotaMiB = value; Raise(); } }
    public int ScratchRetentionDays { get => settings.ScratchRetentionDays; set { settings.ScratchRetentionDays = value; Raise(); } }
    public int PrivateStorageLimitMiB { get => settings.PrivateStorageLimitMiB; set { settings.PrivateStorageLimitMiB = value; Raise(); } }
    public string ProviderDetails { get => providerDetails; private set => Set(ref providerDetails, value); }
    public string SetupDetails { get => setupDetails; private set => Set(ref setupDetails, value); }
    public string SpeechRepairDetails { get => speechRepairDetails; private set => Set(ref speechRepairDetails, value); }
    public string ServiceStatus { get => serviceStatus; private set => Set(ref serviceStatus, value); }
    public string StatusMessage { get => statusMessage; private set => Set(ref statusMessage, value); }
    public JobView? LatestJob => Jobs.MaxBy(j => j.Job.CreatedUtc);
    public bool HasLatestJob => LatestJob is not null;
    private JobView? AttentionJob => Jobs.Where(j => j.NeedsAttention).MaxBy(j => j.Job.CreatedUtc);
    public bool HasAttention => AttentionMessage is { Length: > 0 } message && dismissedAttention != (AttentionHeading, message);
    public string AttentionHeading => queue.PersistenceError.Length > 0 ? "Queue stopped · storage needs attention"
        : operationError.StartsWith("Speech repair needs attention.", StringComparison.Ordinal) ? "Speech repair needs attention"
        : operationError.Length > 0 ? "Action could not finish"
        : speechError.Length > 0 ? "Speech unavailable · setup needs attention" : "A saved narration needs attention";
    public string AttentionMessage => queue.PersistenceError.Length > 0 ? queue.PersistenceError
        : operationError.Length > 0 ? operationError
        : speechError.Length > 0 ? speechError + "\nCheck speech readiness after setup. Saved narrations remain in Your library; retry the existing item after resolving its error."
        : AttentionJob is { } job ? $"{job.Title}: {job.Error}\n{job.Guidance}" : "";
    private void RaiseAttention()
    {
        if (dismissedAttention is not null && dismissedAttention != (AttentionHeading, AttentionMessage)) dismissedAttention = null;
        Raise(nameof(HasAttention)); Raise(nameof(AttentionHeading)); Raise(nameof(AttentionMessage));
    }
    private void ReportError(string message)
    {
        operationError = message;
        dismissedAttention = null;
        StatusMessage = message;
        RaiseAttention();
    }
    public string LibrarySummary => !queueLoaded ? "Local records have not loaded. Repair storage or restore a verified backup." : $"{Jobs.Count} narrations · {Jobs.Count(j => j.Job.Stage == JobStage.Queued)} queued · {Jobs.Count(j => j.IsWorking)} working · {Jobs.Count(j => j.NeedsAttention)} need attention · {Jobs.Count(j => j.Job.Stage == JobStage.Exported)} exported locally";
    public string PauseLabel => queue.Paused ? "Resume queue" : "Pause future jobs";
    public bool HasSelectedJob => SelectedJob is not null;
    public string SelectedSpeechResult => SelectedJob?.Id == checkedJobId ? selectedSpeechResult : "";
    public string SelectedDetailsForCopy => SelectedJob is { } view ? view.CopyableDetails + (SelectedSpeechResult.Length > 0 ? "\n\nLast speech check\n" + SelectedSpeechResult : "") : "";
    public JobView? SelectedJob { get => selectedJob; set { if (Set(ref selectedJob, value)) { Raise(nameof(HasSelectedJob)); Raise(nameof(SelectedSpeechResult)); Raise(nameof(SelectedDetailsForCopy)); } } }
    public ICommand NavigateCommand { get; }
    public ICommand ViewLatestCommand { get; }
    public ICommand ViewAttentionCommand { get; }
    public ICommand DismissAttentionCommand { get; }
    public ICommand CopyDetailsCommand { get; }
    public ICommand CopyCodexCommand { get; }
    public ICommand SelectedReadinessCommand { get; }
    public ICommand RepairSelectedCommand { get; }
    public ICommand RepairSpeechCommand { get; }
    public ICommand RestartDockerSpeechCommand { get; }
    public ICommand QueueCommand { get; }
    public ICommand ReviewCommand { get; }
    public ICommand ChooseFolderCommand { get; }
    public ICommand TestFolderCommand { get; }
    public ICommand ReadinessCommand { get; }
    public ICommand SetupCommand { get; }
    public ICommand AuditionCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand SaveNarrationDefaultsCommand { get; }
    public ICommand UseNarrationDefaultsCommand { get; }
    public ICommand RefreshVoicesCommand { get; }
    public ICommand ResetPronunciationCommand { get; }
    public ICommand CheckEncoderCommand { get; }
    public ICommand ThemeCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand MoveEarlierCommand { get; }
    public ICommand MoveLaterCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand InspectCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand ResumeJobCommand { get; }
    public ICommand ReplaceDestinationCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand CreateVersionCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DeleteAllCommand { get; }
    public ICommand DiagnosticsCommand { get; }
    public ICommand MeasureStorageCommand { get; }
    public ICommand CleanCacheCommand { get; }

    public MainViewModel(AppSettings saved, Workspace? workspace = null, LocalSpeechProvider? speechProvider = null, ISetupRuntime? setupInspection = null, IPlaybackOutput? playbackOutput = null, IPowerEvents? powerEvents = null, IUserNotifications? notifications = null, Action<string>? copyText = null, OneDriveFolders? previousPersonalFolders = null)
    {
        settings = saved; narrationPreferences = new(settings); Workspace = workspace ?? new();
        this.previousPersonalFolders = previousPersonalFolders;
        var previousRemoteListeningFolder = saved.RemoteQueue?.Folder is { Length: > 0 } savedRemoteRoot
            ? new OneDriveFolders(savedRemoteRoot).Listening : null;
        if (OneDriveFolders.NeedsConfirmation(saved.Destination, saved.ConfirmedDestination, previousPersonalFolders?.Listening) ||
            OneDriveFolders.NeedsConfirmation(saved.Destination, saved.ConfirmedDestination, previousRemoteListeningFolder))
            saved.UnconfirmedDestination = saved.Destination;
        writeClipboard = copyText ?? Clipboard.SetText;
        Playback = new(playbackOutput ?? new WpfPlaybackOutput(player));
        Playback.Failed += () => ReportError("Playback failed. Check that the local audio exists and is decodable.");
        Playback.Finished += () => { _ = CleanupFinishedPlaybackAsync(); };
        drafts = new(Workspace);
        store = new SqliteJobStore(Workspace);
        provider = new(Workspace, settings, speechProvider, speechSecrets); publisher = new(Workspace, store);
        setupRuntime = setupInspection ?? new SetupRuntime(Workspace.Root);
        queue = new(Workspace, store, provider, new(settings), publisher) { Paused = settings.QueuePaused, CacheQuotaMiB = settings.CacheQuotaMiB, ScratchRetentionDays = settings.ScratchRetentionDays, PrivateStorageLimitMiB = settings.PrivateStorageLimitMiB };
        auditions = new(Workspace, provider, queue.InferenceGate, (engine, ct) => provider.ReadyAsync(engine, ct, true));
        queue.Changed += _ => Application.Current.Dispatcher.InvokeAsync(() => RefreshJobs(queue.Snapshot()));
        progressTimer.Tick += (_, _) => { foreach (var job in Jobs) job.RefreshActivity(); };
        progressTimer.Start();
        syncTimer.Tick += (_, _) => { _ = RefreshCloudSyncAsync(); OpenRemoteWorker(); };
        syncTimer.Start();
        RefreshVoiceChoices();
        NavigateCommand = Command(p => { Navigate(p?.ToString() ?? "compose"); return Task.CompletedTask; }, false);
        CopyCodexCommand = Command(p => { if (p is string text && text.Length > 0) { Clipboard.SetText(text); StatusMessage = "Copied. Paste into your Codex chat."; } return Task.CompletedTask; }, false);
        ViewLatestCommand = Command(_ => { RevealJob(LatestJob); return Task.CompletedTask; }, false);
        ViewAttentionCommand = Command(_ => { RevealJob(AttentionJob ?? LatestJob); return Task.CompletedTask; }, false);
        DismissAttentionCommand = Command(_ =>
        {
            dismissedAttention = (AttentionHeading, AttentionMessage);
            Raise(nameof(HasAttention));
            return Task.CompletedTask;
        }, false);
        CopyDetailsCommand = Command(_ => { RequireSelected(); Clipboard.SetText(SelectedDetailsForCopy); StatusMessage = "Narration details copied, including the error and repair steps. Source text and spoken script are not included."; return Task.CompletedTask; }, false);
        SelectedReadinessCommand = Command(_ => CheckSavedSpeechAsync(RequireSelected()));
        RepairSelectedCommand = Command(async _ =>
        {
            var job = RequireSelected();
            SetSelectedSpeechResult(job.Id, "Repairing speech for this saved narration…");
            try { await CheckReadinessAsync(true, job.Settings.Engine, repair: true); }
            catch (Exception error) { SetSelectedSpeechResult(job.Id, QueueCoordinator.FriendlyError(error)); throw; }
            await CheckSavedSpeechAsync(job);
            try { await queue.RetryAsync(job.Id); }
            catch (Exception error) { SetSelectedSpeechResult(job.Id, "Speech is ready, but resume failed: " + QueueCoordinator.FriendlyError(error)); throw; }
            RefreshJobs(queue.Snapshot()); Navigate("library");
            StatusMessage = queue.Paused ? "Speech is ready and this saved narration is queued. Choose Resume queue to continue dispatch." : "Speech is ready. This saved narration is queued to resume; no duplicate was created.";
            SetSelectedSpeechResult(job.Id, StatusMessage);
        });
        RepairSpeechCommand = Command(_ => RepairSpeechAsync());
        RestartDockerSpeechCommand = Command(_ => IsHosted ? throw new IOException("Docker Desktop recovery applies to local speech. Select Kokoro or Piper first.") : RepairSpeechAsync(restartDesktop: true));
        QueueCommand = Command(_ => SubmitAsync());
        ReviewCommand = Command(async _ => { var text = Source; var snapshot = CapturePreviewSettings(); var episode = PodcastMode ? CaptureEpisode() : null; var prepared = await Task.Run(() => episode is null ? TextPreparation.Prepare(text, snapshot.ExcludeCode, snapshot.Pronunciation, snapshot.Profile, shutdown.Token) : PodcastScript.Prepare(text, episode, snapshot).Prepared, shutdown.Token); ShowPreparation(prepared, text, snapshot, episode); });
        ChooseFolderCommand = Command(async _ =>
        {
            var path = ChooseFolder(settings.Destination);
            if (path is null) return;
            await publisher.TestDestinationAsync(path);
            var previous = settings.Destination;
            var previousConfirmation = settings.ConfirmedDestination;
            var previousUnconfirmed = settings.UnconfirmedDestination;
            settings.Destination = path;
            settings.ConfirmedDestination = path;
            settings.UnconfirmedDestination = null;
            try { await SaveSettingsAsync(); }
            catch
            {
                settings.Destination = previous;
                settings.ConfirmedDestination = previousConfirmation;
                settings.UnconfirmedDestination = previousUnconfirmed;
                throw;
            }
            Raise(nameof(DestinationDisplay)); Raise(nameof(AdminFolders));
            StatusMessage = "Output folder saved. Only completed MP3s will be exported here.";
        });
        TestFolderCommand = Command(async _ => { await publisher.TestDestinationAsync(settings.Destination); StatusMessage = "Local write access passed. OneDrive cloud upload is still unknown."; });
        ReadinessCommand = Command(_ => CheckReadinessAsync(true));
        SetupCommand = Command(async _ => { await RefreshSetupAsync(); StatusMessage = "Setup inspection finished. Corporate approval and real narration acceptance remain separate."; });
        AuditionCommand = Command(p => p?.ToString() == "expressive" ? AuditionAsync(AuditionRequest.Expressive(CapturePreviewSettings()), false) : AuditionAsync(p?.ToString() == "selection"));
        SaveSettingsCommand = Command(async _ => { await SaveSettingsAsync(); StatusMessage = "Settings saved. Use Save as my defaults to retain narration choices."; });
        SaveNarrationDefaultsCommand = Command(_ => SaveNarrationDefaultsAsync());
        UseNarrationDefaultsCommand = Command(_ => { RestoreNarrationDefaults(); StatusMessage = "Saved defaults restored for this narration."; return Task.CompletedTask; });
        RefreshVoicesCommand = Command(_ => RefreshVoiceLibraryAsync());
        ResetPronunciationCommand = Command(_ => { settings.PronunciationProfile = new(); RaiseProfile(); RaiseNarrationChoices(); StatusMessage = "English profile selected for this narration. Save as my defaults to retain it."; return Task.CompletedTask; });
        CheckEncoderCommand = Command(_ => CheckEncoderAsync());
        ThemeCommand = Command(_ => { App.ToggleTheme(); return Task.CompletedTask; }, false);
        PauseCommand = Command(async _ => { if (queue.Paused && queue.PersistenceError.Length > 0) throw new IOException(queue.PersistenceError); queue.Paused = !queue.Paused; settings.QueuePaused = queue.Paused; RefreshJobs(queue.Snapshot()); await SaveSettingsAsync(); StatusMessage = queue.Paused ? "Future dispatch paused. The current narration can finish." : "Queue resumed."; });
        MoveEarlierCommand = Command(_ => queue.MovePendingAsync(RequireSelected().Id, -1, shutdown.Token));
        MoveLaterCommand = Command(_ => queue.MovePendingAsync(RequireSelected().Id, 1, shutdown.Token));
        PlayCommand = Command(async _ => { var job = RequireSelected(); await StopPlaybackAsync(false); var file = Workspace.FinalPath(job); if (!File.Exists(file) || job.FinalHash.Length == 0 || await Infrastructure.Workspace.HashFileAsync(file) != job.FinalHash) throw new IOException("No validated local audio is available for this narration."); Playback.Open(file, job.Title); StatusMessage = "Playing local audio. Pause, seek or skip with the playback controls."; });
        StopCommand = Command(_ => StopPlaybackAsync(true));
        OpenFolderCommand = Command(async parameter =>
        {
            var job = parameter is JobView row
                ? queue.Snapshot().SingleOrDefault(j => j.Id == row.Id) ?? throw new ArgumentException("This narration no longer exists. Refresh the library.")
                : RequireSelected();
            if (parameter is JobView)
            {
                if (!new JobView(job, Workspace).CanOpenFolder) throw new ArgumentException("This narration has no completed MP3 to locate.");
                SelectedJob = Jobs.FirstOrDefault(j => j.Id == job.Id);
            }
            var selectedFile = await AudioFolderNavigation.ShowAsync(job, Workspace);
            StatusMessage = selectedFile ? "The MP3 is selected in its folder."
                : job.ExportCommitted || job.FinalHash.Length > 0 ? "Folder opened. The recorded MP3 is missing or moved." : "Output folder opened.";
        });
        InspectCommand = Command(_ => { var job = RequireSelected(); ShowPreparation(job.Prepared, job.Source, job.Settings, job.Episode); return Task.CompletedTask; });
        RetryCommand = Command(_ => ResumeAsync(RequireSelected()));
        ResumeJobCommand = Command(async parameter =>
        {
            var row = parameter as JobView ?? throw new ArgumentException("Choose a saved narration to resume.");
            var job = queue.Snapshot().SingleOrDefault(j => j.Id == row.Id) ?? throw new ArgumentException("This narration no longer exists. Refresh the library.");
            if (!new JobView(job, Workspace).CanResume) throw new ArgumentException("This narration is already queued, running, exported or pending removal.");
            SelectedJob = Jobs.FirstOrDefault(j => j.Id == job.Id);
            await ResumeAsync(job);
        });
        ReplaceDestinationCommand = Command(async _ => { var job = RequireSelected(); var path = ChooseFolder(); if (path is not null) { await publisher.TestDestinationAsync(path); await queue.RetryAsync(job.Id, path); StatusMessage = queue.Snapshot().Single(j => j.Id == job.Id).ExportNotice is { Length: > 0 } notice ? notice : "Narration queued in the selected output folder."; } });
        CancelCommand = Command(async _ => { var id = RequireSelected().Id; await queue.CancelAsync(id); StatusMessage = "Cancellation settled. Exported files remain exported; validated chunks are retained for retry."; });
        CreateVersionCommand = Command(_ =>
        {
            CreateVersionDraft(RequireSelected(), () => MessageBox.Show(Application.Current.MainWindow,
                "Replace the current narration draft with the selected narration's saved script and settings?",
                "Create new version", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK);
            return Task.CompletedTask;
        });
        OpenOriginalVersionCommand = Command(_ =>
        {
            var id = RequireSelected().Version?.RootJobId;
            var original = Jobs.FirstOrDefault(j => j.Id == id) ?? throw new ArgumentException("The original narration is no longer in the library. This version retains its own script and settings.");
            RevealJob(original); return Task.CompletedTask;
        }, false);
        DeleteCommand = Command(_ => DeleteAsync(false));
        DeleteAllCommand = Command(_ => DeleteAsync(true));
        DiagnosticsCommand = Command(_ => DiagnosticsAsync());
        MeasureStorageCommand = Command(_ => RefreshStorageAsync());
        CleanCacheCommand = Command(async _ => { ValidateRetention(); queue.CacheQuotaMiB = CacheQuotaMiB; queue.ScratchRetentionDays = ScratchRetentionDays; var result = await queue.CleanCacheAsync(shutdown.Token); await RefreshStorageAsync(); StatusMessage = $"Cleanup removed {result.FilesRemoved} files ({result.BytesRemoved / 1048576.0:0.0} MiB). {result.Failures} files could not be removed. Protected data and exports are retained."; });
        InitializeNarrationTools();
        InitializeComparison();
        InitializeNaturalDelivery();
        InitializePodcast();
        InitializePromptBuilder();
        InitializeLibraryText();
        InitializeLifecycle(powerEvents, notifications);
    }
    private ICommand Command(Func<object?, Task> action, bool clearsError = true) => new AsyncCommand(async p =>
    {
        await operations.RunAsync(() => action(p));
        if (clearsError) { operationError = ""; RaiseAttention(); }
    }, e => ReportError(QueueCoordinator.FriendlyError(e)));
    private void Navigate(string value) { if (value != "prompt") CancelGoalRecording(); page = value; Raise(nameof(IsCompose)); Raise(nameof(IsLibrary)); Raise(nameof(IsSettings)); Raise(nameof(IsAdmin)); Raise(nameof(IsCodex)); Raise(nameof(IsPromptBuilder)); Raise(nameof(PrimaryActionCommand)); Raise(nameof(PageHeading)); }
    private void SetSelectedSpeechResult(string id, string result) { checkedJobId = id; selectedSpeechResult = result; Raise(nameof(SelectedSpeechResult)); Raise(nameof(SelectedDetailsForCopy)); }
    private Job RequireSelected() => SelectedJob?.Job ?? throw new ArgumentException("Select a narration first.");
    private async Task ResumeAsync(Job job)
    {
        await provider.ResetRecoveryBudgetAsync(job.Settings.Engine, shutdown.Token);
        await queue.RetryAsync(job.Id);
        RefreshJobs(queue.Snapshot());
        StatusMessage = queue.Paused
            ? "This narration is queued to resume. Choose Resume queue to continue. Completed segments are retained."
            : "This narration is queued to resume from its saved progress. Completed segments are retained.";
    }
    internal void RefreshJobs(IReadOnlyList<Job> snapshots)
    {
        // A running synthesis stage has passed this job's captured readiness
        // check. Retire only that engine's older readiness warning.
        if (snapshots.Any(j => j.Stage == JobStage.Synthesizing && j.Activity.Read().Running && j.Settings.Engine == speechErrorEngine))
        { speechError = ""; speechErrorEngine = ""; }
        var byId = Jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);
        var ordered = LibraryQuery.Apply(snapshots, "", Core.LibraryFilter.All, Core.LibrarySort.QueueThenNewest);
        var rows = ordered.Select(job =>
        {
            if (!byId.TryGetValue(job.Id, out var row)) row = new(job, Workspace, queue.Paused);
            else row.Update(job, queue.Paused);
            return row;
        }).ToArray();
        ReconcileRows(Jobs, rows);
        RefreshLibrary();
        Raise(nameof(LibrarySummary));
        Raise(nameof(PauseLabel));
        Raise(nameof(LatestJob)); Raise(nameof(HasLatestJob)); RaiseAttention();
        ScheduleEstimate();
        NotifyJobChanges(snapshots);
        if (queue.PersistenceError.Length > 0) StatusMessage = queue.PersistenceError;
        _ = RefreshCloudSyncAsync();
    }
    private static void ReconcileRows(ObservableCollection<JobView> collection, IReadOnlyList<JobView> rows)
    {
        var retained = rows.ToHashSet();
        for (var i = collection.Count - 1; i >= 0; i--) if (!retained.Contains(collection[i])) collection.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < collection.Count && ReferenceEquals(collection[i], rows[i])) continue;
            var previous = collection.IndexOf(rows[i]);
            if (previous < 0) collection.Insert(i, rows[i]); else collection.Move(previous, i);
        }
    }
    private void RefreshLibrary()
    {
        var selected = SelectedJob;
        var byId = Jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);
        ReconcileRows(LibraryJobs, LibraryQuery.Apply(Jobs.Select(j => j.Job), LibrarySearch, LibraryFilter, LibrarySort).Select(j => byId[j.Id]).ToArray());
        SelectedJob = selected is not null && LibraryJobs.Contains(selected) ? selected : LibraryJobs.FirstOrDefault();
        Raise(nameof(LibraryResultSummary));
    }
    private void RevealJob(JobView? row)
    {
        LibrarySearch = ""; LibraryFilter = Core.LibraryFilter.All;
        SelectedJob = row; Navigate("library");
    }
    private async Task RefreshCloudSyncAsync()
    {
        if (checkingSync || shutdown.IsCancellationRequested) return;
        checkingSync = true;
        try
        {
            var rows = Jobs.Where(j => j.ShowCloudSync).ToArray();
            var states = await Task.Run(() => rows.Select(row => CloudFileSync.Read(row.Job)).ToArray());
            if (!shutdown.IsCancellationRequested)
                for (var i = 0; i < rows.Length; i++)
                    if (Jobs.Contains(rows[i])) rows[i].RefreshCloudSync(states[i]);
        }
        finally { checkingSync = false; }
    }
    public Task InitializeAsync() => operations.RunAsync(InitializeCoreAsync);
    private async Task InitializeCoreAsync()
    {
        try { using var trace = new StartupStepTrace(StartupPhase.DraftLoad); var saved = await drafts.LoadAsync(shutdown.Token); DraftTitle = saved.Title; Source = saved.Source; GenerationPrompt = saved.GenerationPrompt ?? ""; RestorePromptDraft(saved.PromptDraft); RestoreVersionDraft(saved.Version); RestorePodcastDraft(saved.Podcast); trace.Complete(); }
        catch (IOException error) { AppLogging.Failure("DraftLoad", error); draftLoadFailed = true; ReportError(error.Message); }
        loading = false;
        string? previewNotice = null;
        try { using var trace = new StartupStepTrace(StartupPhase.AuditionRecovery); await Task.Run(() => auditions.RecoverAsync(shutdown.Token)); trace.Complete(); }
        catch (IOException error) { AppLogging.Failure("AuditionRecovery", error); previewNotice = "An interrupted voice preview needs inspection. Its files were preserved in private storage."; }
        using (var trace = new StartupStepTrace(StartupPhase.QueueRecovery)) { await Task.Run(() => queue.InitializeAsync(shutdown.Token)); queueLoaded = true; Raise(nameof(LibrarySummary)); trace.Complete(); }
        OpenRemoteWorker();
        try { using var trace = new StartupStepTrace(StartupPhase.SpeechReadiness); await CheckReadinessAsync(); trace.Complete(); } catch (Exception error) { AppLogging.Failure("InitialSpeechReadiness", error); StatusMessage = QueueCoordinator.FriendlyError(error); }
        await RefreshVoiceLibraryAsync();
        if (previewNotice is not null) ReportError(previewNotice);
    }
    private void ScheduleDraftSave()
    {
        if (loading) return;
        draftDirty = true;
        draftSave?.Cancel();
        draftSave = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        _ = SaveDraftAsync(CaptureDraft(), draftSave.Token);
    }
    private async Task SaveDraftAsync(Draft draft, CancellationToken ct)
    {
        try
        {
            await Task.Delay(500, ct);
            await draftGate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested(); var preserved = await drafts.SaveAsync(draft, ct); draftLoadFailed = false;
                if (preserved is not null) StatusMessage = "The unreadable original draft was preserved in local recovery storage. Your current draft is saved.";
            }
            finally { draftGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (IOException error) { AppLogging.Failure("DraftAutosave", error); ReportError("Draft autosave failed. Keep this window open and check disk space."); }
    }
    private Task SaveSettingsAsync()
    {
        ValidateRetention(); queue.CacheQuotaMiB = CacheQuotaMiB; queue.ScratchRetentionDays = ScratchRetentionDays; queue.PrivateStorageLimitMiB = PrivateStorageLimitMiB; settings.QueuePaused = queue.Paused;
        return Workspace.SaveSettingsAsync(narrationPreferences.ForPersistence());
    }
    private void RefreshVoiceChoices()
    {
        var selected = Voice;
        var installed = settings.Providers.TryGetValue(Engine, out var info) && info.State == "ready" && (!IsHosted || info.Fingerprint == CurrentSpeech.Identity(Engine)) ? info.Voices : [];
        var choices = SpeechVoiceCatalog.Choices(Engine, installed, selected).Select(v => provider.VoiceNames.TryGetValue(Engine + ":" + v.Id, out var name) ? v with { DisplayName = name } : v).ToArray();
        if (!Voices.SequenceEqual(choices)) { Voices = new(choices); Raise(nameof(Voices)); }
        Raise(nameof(Voice)); Raise(nameof(VoiceLibrarySummary)); RaiseNarrationChoices(); RaiseLocalVoice();
    }
    private void RestoreNarrationDefaults()
    {
        var previousEngine = Engine;
        narrationPreferences.UseDefaults(); RefreshVoiceChoices(); ProviderChanged();
        Raise(nameof(Engine)); Raise(nameof(Voice)); Raise(nameof(Speed)); Raise(nameof(SpeedLabel));
        Raise(nameof(ExcludeCode)); Raise(nameof(Pronunciation)); RaiseProfile();
        if (Engine != previousEngine && !loading) _ = RefreshChangedEngineAsync(Engine);
    }
    private async Task SaveNarrationDefaultsAsync()
    {
        var selected = narrationPreferences.Current;
        selected.Validate();
        settings.Providers.TryGetValue(selected.Engine, out var cached);
        var info = await provider.CaptureForSubmissionAsync(selected.Engine, cached, shutdown.Token);
        if (!info.Voices.Contains(selected.Voice)) throw new ArgumentException("Choose an installed voice before saving narration defaults. Refresh voices to update the list.");
        if (narrationPreferences.Current != selected) throw new IOException("Narration choices changed while checking the voice. Save defaults again with your current choices.");
        settings.Providers[selected.Engine] = info;
        selected.LocalVoice?.RequireAvailable(info, selected.Voice);
        var before = narrationPreferences.Defaults;
        var previousVoices = new Dictionary<string, string>(settings.DefaultVoices);
        narrationPreferences.SaveDefaults();
        try { await SaveSettingsAsync(); }
        catch
        {
            settings.DefaultVoices = previousVoices;
            narrationPreferences.RestoreSavedDefaults(before);
            throw;
        }
        RefreshVoiceChoices(); RaiseNarrationChoices();
        StatusMessage = "Narration defaults saved. Create MP3 will use them for each new narration; saved jobs keep their original choices.";
    }
    private async Task RefreshChangedEngineAsync(string engine)
    {
        try { await operations.RunAsync(() => RefreshVoiceEngineAsync(engine)); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppLogging.Failure("VoiceLibraryRefresh", error);
            if (Engine == engine) ServiceStatus = "Voice refresh needs attention · check speech readiness";
        }
    }
    private async Task RefreshVoiceEngineAsync(string engine)
    {
        var info = await provider.ProbeAsync(engine, shutdown.Token);
        if (info.State != "ready") throw new IOException("The speech engine is still loading or needs repair. Check speech readiness to refresh its voices.");
        settings.Providers[engine] = info;
        if (engine == Engine) { RefreshVoiceChoices(); ServiceStatus = engine + (SpeechProviders.IsHosted(engine) ? " · hosted account ready" : " · ready on this laptop"); }
        await SaveSettingsAsync();
    }
    private async Task RefreshVoiceLibraryAsync()
    {
        var results = new List<string>();
        foreach (var engine in IsHosted ? new[] { Engine } : new[] { "kokoro", "piper" })
        {
            try { await RefreshVoiceEngineAsync(engine); results.Add($"{engine}: {settings.Providers[engine].Voices.Length} voices"); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { throw; }
            catch (Exception error) { AppLogging.Failure("VoiceLibraryRefresh", error); results.Add(engine + ": refresh unavailable; check speech readiness"); }
        }
        StatusMessage = string.Join(" · ", results);
    }
    private void ValidateRetention()
    {
        if (CacheQuotaMiB is < 1 or > 102400 || ScratchRetentionDays is < 1 or > 3650 || PrivateStorageLimitMiB is < 128 or > 1048576)
            throw new ArgumentException("Use cache quota 1–102400 MiB, age 1–3650 days, and private storage limit 128–1048576 MiB.");
    }
    private async Task RefreshStorageAsync()
    {
        var usage = await queue.MeasureStorageAsync(shutdown.Token);
        storageSummary = $"{usage.TotalBytes / 1048576.0:0.0} MiB total · {usage.CacheBytes / 1048576.0:0.0} MiB intermediates · {usage.ReclaimableBytes / 1048576.0:0.0} MiB eligible for cleanup · {usage.ReservedBytes / 1048576.0:0.0} MiB reserved for pending work.";
        if (queue.MaintenanceError.Length > 0) storageSummary += "\nAutomatic cleanup needs attention: " + queue.MaintenanceError;
        Raise(nameof(StorageDetails));
    }
    private async Task<ProviderInfo> CheckReadinessAsync(bool explicitRetry = false, string? savedEngine = null, CancellationToken? operationToken = null, bool repair = false)
    {
        var engine = savedEngine ?? Engine;
        ServiceStatus = "Checking " + engine + "…";
        ProviderInfo info;
        try
        {
            if (repair)
            {
                var result = await provider.RepairAsync(engine, operationToken ?? shutdown.Token);
                info = result.Provider; SpeechRepairDetails = result.Detail;
            }
            else info = await provider.ReadyAsync(engine, operationToken ?? shutdown.Token, explicitRetry);
        }
        catch (Exception error)
        {
            if (engine == Engine || savedEngine is not null)
            {
                ServiceStatus = "Speech unavailable · needs attention";
                speechErrorEngine = engine;
                speechError = engine + ": " + QueueCoordinator.FriendlyError(error); RaiseAttention();
            }
            throw;
        }
        settings.Providers[engine] = info;
        await SaveSettingsAsync();
        if (engine == Engine)
        {
            RefreshVoiceChoices();
            ServiceStatus = engine + (SpeechProviders.IsHosted(engine) ? " · hosted account ready" : " · ready on this laptop");
            ProviderDetails = $"Contract v1 · {info.Engine}\nModel: {info.Fingerprint}\nEncoder: {encoderVersion}";
        }
        else if (savedEngine is not null) ServiceStatus = engine + (SpeechProviders.IsHosted(engine) ? " · hosted account ready" : " · ready on this laptop");
        if (speechErrorEngine == engine) { speechError = ""; speechErrorEngine = ""; RaiseAttention(); }
        return info;
    }
    private async Task RefreshSetupAsync()
    {
        if (IsHosted) { await CheckEncoderAsync(); SetupDetails = ProviderHelp + "\n" + HostedKeyStatus + "\n" + encoderVersion; return; }
        SetupDetails = "Checking setup without starting or changing services…";
        var report = await new SetupDiagnostics(setupRuntime).CheckAsync(settings, shutdown.Token);
        SetupDetails = report.Display;
    }
    private async Task CheckSavedSpeechAsync(Job job)
    {
        SetSelectedSpeechResult(job.Id, $"Checking / starting {job.Settings.Engine} for this saved narration…");
        try
        {
            var info = await provider.ReadyForJobAsync(job, shutdown.Token);
            if (info.Fingerprint != job.Settings.ProviderFingerprint || (job.Settings.ProviderImageId is not null && info.ImageId != job.Settings.ProviderImageId))
                throw new IOException("The speech model or image changed since submission. Restore the original compatible service for this saved narration, or use Use as a new draft to narrate with the new model. Existing chunks cannot be mixed with another model.");
            StatusMessage = $"{job.Settings.Engine} is ready for this saved narration. Choose Retry / resume to continue it; choose Resume queue if paused.";
            SetSelectedSpeechResult(job.Id, StatusMessage);
        }
        catch (Exception error) { SetSelectedSpeechResult(job.Id, $"{job.Settings.Engine}: {QueueCoordinator.FriendlyError(error)}"); throw; }
    }
    private async Task RepairSpeechAsync(bool restartDesktop = false)
    {
        var results = new List<string>(); var failures = new List<string>(); var selectedReady = false; var needsProvisioning = false;
        if (restartDesktop)
        {
            SpeechRepairDetails = "Checking speech activity and reservations, then restarting Docker Desktop. This interrupts other Docker containers. Restart allows up to three minutes; each engine repair has its own two-minute limit.";
            try { results.Add(await provider.RestartDockerDesktopAsync(shutdown.Token)); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                SpeechRepairDetails = "Docker Desktop restart needs attention.\n" + QueueCoordinator.FriendlyError(error);
                throw new IOException(SpeechRepairDetails, error);
            }
        }
        foreach (var engine in IsHosted ? new[] { Engine } : new[] { "kokoro", "piper" })
        {
            SpeechRepairDetails = string.Join("\n\n", results.Append($"Checking / starting {engine}… Readiness allows up to two minutes per engine."));
            try
            {
                await CheckReadinessAsync(true, engine, repair: true);
                results.Add($"{engine}: ready. " + SpeechRepairDetails);
                if (engine == Engine) selectedReady = true;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                needsProvisioning |= error is SpeechSetupException;
                var failure = engine + ": " + (error is SpeechSetupException setup ? setup.Explanation + "\n" + setup.ImmediateStep : QueueCoordinator.FriendlyError(error));
                results.Add(failure); failures.Add(failure);
            }
        }
        SpeechRepairDetails = string.Join("\n\n", results) + (needsProvisioning && !IsHosted ? "\n\n" + SpeechRepairGuidance.Provisioning : "") + "\n\nSaved failed narrations remain in Your library. Use Repair speech & resume on the existing item to continue it.";
        await RefreshSetupAsync();
        if (failures.Count > 0)
        {
            if (selectedReady) ServiceStatus = Engine + " · ready; another speech service needs attention";
            throw new IOException("Speech repair needs attention.\n" + string.Join("\n\n", failures) + (needsProvisioning && !IsHosted ? "\n\n" + SpeechRepairGuidance.Provisioning : ""));
        }
        StatusMessage = "Selected speech services are ready. Setup has been refreshed. Resume the existing saved narration in Your library.";
    }
    private async Task SubmitAsync()
    {
        if (!queueLoaded) throw new IOException("Local queue records have not loaded. Repair storage or restore a verified compatible backup before submitting. Your draft is retained.");
        if (DestinationNeedsConfirmation || string.IsNullOrWhiteSpace(settings.Destination))
            throw new ArgumentException("Use Choose folder to select or confirm your MP3 output folder before creating an MP3. For OneDrive, choose a folder in the intended account. Your draft is retained.");
        var text = Source; var title = DraftTitle.Trim(); var choices = narrationPreferences.Current;
        var versionDraftSnapshot = draftVersion;
        var suggestedTitle = versionDraftSnapshot is null ? null : SuggestedVersionTitle(versionDraftSnapshot);
        var version = CaptureSubmittedVersion();
        var generationPromptSnapshot = string.IsNullOrWhiteSpace(GenerationPrompt) ? null : GenerationPrompt;
        DraftStore.ValidateGenerationPrompt(generationPromptSnapshot);
        var engine = Engine; var voice = Voice; var speed = Speed; var exclusion = ExcludeCode; var dictionary = Pronunciation; var destination = settings.Destination;
        var profile = CaptureProfile(); var speech = IsHosted ? CurrentSpeech : null; var local = choices.LocalVoice;
        if (!PodcastMode) local?.Validate(engine, voice);
        var episode = PodcastMode ? CaptureEpisode() : null;
        if (episode is not null && validatedPodcastIdentity != PodcastValidationIdentity(episode)) throw new ArgumentException("Validate the current podcast dialogue and cast before creating an MP3.");
        if (episode is not null)
        {
            voice = episode.Speakers[0].Voice; speed = episode.Speakers[0].Speed;
            if (local is not null) local = local with { BlendVoice = "", NoiseScale = null, NoiseWidth = null, GainDb = 0 };
            if (speech is not null) speech = speech with { Delivery = episode.Speakers[0].Delivery, Emotion = episode.Speakers[0].Emotion };
        }
        var snapshot = new NarrationSettings(engine, voice, speed, exclusion, dictionary, "", profile, Speech: speech, LocalVoice: local);
        var rendered = episode is null ? default : PodcastScript.Prepare(text, episode, snapshot);
        var prepared = episode is null ? await Task.Run(() => TextPreparation.Prepare(text, exclusion, dictionary, profile, shutdown.Token), shutdown.Token) : rendered.Prepared;
        ValidateRetention();
        await queue.CleanCacheAsync(shutdown.Token);
        var usage = await queue.MeasureStorageAsync(shutdown.Token);
        var drive = new DriveInfo(Path.GetPathRoot(Workspace.Root)!);
        StorageBudget.EnsureFits(usage, prepared.Script, PrivateStorageLimitMiB, drive.AvailableFreeSpace);
        if (title.Length == 0) title = TextPreparation.SuggestTitle(text);
        await publisher.TestDestinationAsync(destination, shutdown.Token);
        settings.Providers.TryGetValue(engine, out var cached);
        var info = await provider.CaptureForSubmissionAsync(engine, cached, shutdown.Token);
        if (episode is null ? !info.Voices.Contains(voice) : episode.Speakers.Any(s => !info.Voices.Contains(s.Voice))) throw new ArgumentException("Select an available voice for every speaker after checking readiness.");
        if (speech is not null && info.Fingerprint != speech.Identity(engine)) throw new IOException("Speech model changed during submission. Check the current model and submit again.");
        if (episode is null) local?.RequireAvailable(info, voice);
        else foreach (var member in episode.Speakers) PodcastScript.LocalDelivery(member, snapshot)?.RequireAvailable(info, member.Voice);
        settings.Providers[engine] = info;
        var job = new Job { Title = title, Source = text, Prepared = prepared, Settings = new(engine, voice, speed, exclusion, dictionary, info.Fingerprint, profile, info.ImageId, speech, local), Destination = destination, Episode = episode, GenerationPrompt = generationPromptSnapshot };
        AssignSubmittedVersion(job, version, suggestedTitle);
        if (episode is not null) { job.Chunks = rendered.Units; job.ChunkingVersion = PodcastScript.ChunkVersion; job.AudioContractVersion = PodcastScript.AudioVersion; }
        NaturalChunker.ConfigureNew(job);
        await queue.AddAsync(job, shutdown.Token);
        RefreshJobs(queue.Snapshot());
        RevealJob(Jobs.Single(j => j.Id == job.Id));
        if (Source == text && draftVersion == versionDraftSnapshot && (episode is null ? !PodcastMode : PodcastMode && episode.Identity == CaptureEpisode().Identity)) { ClearVersionDraft(); if (GenerationPrompt == generationPromptSnapshot || generationPromptSnapshot is null && string.IsNullOrWhiteSpace(GenerationPrompt)) GenerationPrompt = ""; Source = ""; DraftTitle = ""; if (narrationPreferences.Current == choices) RestoreNarrationDefaults(); }
        StatusMessage = "Narration saved. Its progress is shown here. You do not need to queue it again.";
        DraftQueued?.Invoke();
        await SaveSettingsAsync();
    }
    private async Task AuditionAsync(bool selection)
    {
        if (PodcastMode && selection) throw new ArgumentException("Open Review spoken text to audition an excerpt with its podcast speaker. Select text within one speaker's turn; labels are excluded.");
        var snapshot = CapturePreviewSettings();
        var request = selection ? AuditionRequest.Selection(selectionSource, selectionStart, selectionLength, snapshot) : AuditionRequest.Standard(snapshot);
        await AuditionAsync(request, selection);
    }
    private NarrationSettings CapturePreviewSettings() => new(Engine, Voice, Speed, ExcludeCode, Pronunciation, "", CaptureProfile(), Speech: IsHosted ? CurrentSpeech : null, LocalVoice: narrationPreferences.Current.LocalVoice);
    private async Task AuditionAsync(AuditionRequest request, bool selection)
    {
        if (ComparisonBusy) throw new IOException("Stop the voice comparison render before starting another audition.");
        if (queue.PowerSuspended) throw new IOException("Local speech is held after suspend. Recheck wake recovery before auditioning.");
        var generation = ++auditionGeneration;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        activeAudition = cancellation;
        try
        {
            Playback.Stop();
            await CleanupAuditionAsync();
            StatusMessage = SpeechProviders.IsHosted(request.Settings.Engine) ? "Preparing a hosted audition; provider charges may apply. It waits for current generation. Stop cancels local waiting, but a posted request may still be billed." : "Preparing a local audition. It waits for current narration before using speech. Use Stop audition to cancel.";
            var audio = await auditions.GenerateAsync(request, cancellation.Token);
            if (generation != auditionGeneration || cancellation.IsCancellationRequested)
            { await auditions.RemoveAsync(audio); return; }
            auditionAudio = audio;
            Playback.Open(OwnedFileRemoval.Resolve(Workspace.Root, audio.RelativePath), selection ? "Selected spoken excerpt" : request.Source == AuditionRequest.ExpressiveSample ? "Expressive voice sample" : "Standard voice sample");
            StatusMessage = selection ? "Playing the selected excerpt with its captured voice and pronunciation settings." : request.Source == AuditionRequest.ExpressiveSample ? "Playing the expressive sample with its captured voice profile." : "Playing the standard voice sample with its captured pronunciation settings.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { if (!shutdown.IsCancellationRequested && generation == auditionGeneration) StatusMessage = "Audition stopped."; }
        finally { if (ReferenceEquals(activeAudition, cancellation)) activeAudition = null; }
    }
    private async Task StopPlaybackAsync(bool showStatus, bool cancelComparison = true)
    {
        if (cancelComparison) comparisonCancellation?.Cancel();
        ++auditionGeneration;
        var pending = activeAudition is not null;
        activeAudition?.Cancel(); Playback.Stop();
        await CleanupAuditionAsync();
        if (showStatus) StatusMessage = pending ? "Playback stopped. Audition cancellation requested." : "Playback stopped.";
    }
    private async Task CleanupAuditionAsync()
    {
        await auditionCleanup.WaitAsync();
        try
        {
            if (auditionAudio is not { } audio) return;
            await auditions.RemoveAsync(audio);
            auditionAudio = null;
        }
        finally { auditionCleanup.Release(); }
    }
    private async Task CleanupFinishedPlaybackAsync()
    {
        try { await operations.RunAsync(CleanupAuditionAsync); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception error) { AppLogging.Failure("FinishedPlaybackCleanup", error); ReportError("Preview cleanup needs attention. Its ownership record is retained for recovery."); }
    }
    private async Task CheckEncoderAsync()
    {
        var encoder = await ProcessRunner.RunAsync(Ffmpeg, ["-version"], TimeSpan.FromSeconds(10), shutdown.Token);
        var probe = await ProcessRunner.RunAsync(Ffprobe, ["-version"], TimeSpan.FromSeconds(10), shutdown.Token);
        if (encoder.ExitCode != 0 || probe.ExitCode != 0) throw new IOException("FFmpeg or FFprobe did not respond successfully.");
        encoderVersion = encoder.Output.Split('\n')[0];
        ProviderDetails += "\n" + encoderVersion;
        StatusMessage = "FFmpeg and FFprobe are available. Full audio validation runs for each narration.";
    }
    private static string? ChooseFolder(string? current = null)
    {
        var dialog = new OpenFolderDialog { Title = "Choose an MP3 output folder in the intended account", Multiselect = false };
        if (Directory.Exists(current)) dialog.InitialDirectory = current;
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }
    private void ShowPreparation(PreparedText prepared, string source, NarrationSettings snapshot, PodcastEpisode? episode = null) =>
        new PreparationWindow(prepared, source, text => operations.RunAsync(() => AuditionAsync(AuditionRequest.ApprovedExcerpt(text, snapshot), true)), () => StopCommand.Execute(null),
            episode is null ? null : (text, offset) => operations.RunAsync(() =>
            {
                var position = 0; SourceSpan? selected = null;
                foreach (var span in prepared.Spans) { if (offset >= position && offset + text.Length <= position + span.Narration.Length && span.Kind.StartsWith("podcast dialogue · ", StringComparison.Ordinal)) selected = span; position += span.Narration.Length; }
                if (selected is null) throw new ArgumentException("Select spoken text within one podcast turn to audition its captured voice.");
                var speaker = episode.Speakers.Single(s => selected.Kind == "podcast dialogue · " + s.Name);
                var voice = snapshot with { Voice = speaker.Voice, Speed = speaker.Speed, Speech = snapshot.Speech is { } speech ? speech with { Delivery = speaker.Delivery, Emotion = speaker.Emotion } : null };
                return AuditionAsync(AuditionRequest.ApprovedExcerpt(text, voice), true);
            }))
        { Owner = Application.Current.MainWindow }.ShowDialog();
    private async Task DeleteAsync(bool all)
    {
        var ids = all ? Jobs.Select(j => j.Id).ToArray() : [RequireSelected().Id];
        if (ids.Length == 0) { StatusMessage = "There are no managed narrations to delete."; return; }
        var review = await Task.Run(() => queue.ReviewDeletionAsync(ids));
        var choice = new DeleteWindow(review.Items, review.RecordedExportRemovals, review.PendingRequests) { Owner = Application.Current.MainWindow };
        if (choice.ShowDialog() != true) return;
        await StopPlaybackAsync(false);
        var deleteExports = choice.DeleteExports;
        var result = await Task.Run(() => queue.DeleteManyAsync(ids, deleteExports));
        Raise(nameof(PauseLabel));
        StatusMessage = result.Failed == 0 ? $"Deleted {result.Removed} managed narrations. Unrelated files were preserved. External retention and phone copies remain outside this app's control." :
            $"Deleted {result.Removed} of {result.Items.Count} narrations. {result.Failed} remain pending removal: {string.Join(" ", result.Items.Where(i => !i.Removed).Select(i => $"{i.Title} ({i.Id[..8]}): {i.Error}"))}";
    }
    private async Task DiagnosticsAsync()
    {
        var dialog = new SaveFileDialog { Title = "Export redacted diagnostics", FileName = "CommuteCast-diagnostics.json", Filter = "JSON file|*.json" };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        var package = await Task.Run(() => new DiagnosticExporter(Workspace, store).BuildAsync(queue.Snapshot(), encoderVersion, shutdown.Token));
        await File.WriteAllTextAsync(dialog.FileName, package, shutdown.Token);
        StatusMessage = "Redacted diagnostics exported. No source, script, title, audio, or corporate path is included.";
    }
    internal async Task PrepareUpdateAsync()
    {
        var wasPaused = queue.Paused;
        await operations.StopAsync();
        await queue.DrainAsync();
        await StopRemoteWorkerAsync();
        await DisposeAsync();
        // Disposal persists the temporary drain pause. Restore the user's dispatch preference.
        var saved = await Workspace.LoadSettingsAsync();
        saved.QueuePaused = wasPaused;
        await Workspace.SaveSettingsAsync(saved);
    }

    public void ValidateForMaintenance() => ValidateRetention();
    public ValueTask DisposeAsync() => new(disposal ??= DisposeCoreAsync());
    private async Task DisposeCoreAsync()
    {
        CancelGoalRecording();
        progressTimer.Stop();
        syncTimer.Stop();
        powerEvents.Changed -= PowerChanged; powerEvents.Dispose(); notifications.Dispose();
        var settled = operations.StopAsync();
        draftSave?.Cancel(); shutdown.Cancel(); Playback.Stop();
        await settled.WaitAsync(TimeSpan.FromSeconds(20));
        await StopRemoteWorkerAsync();
        Playback.Dispose(); // An already admitted playback action may have finished after the first stop.
        await ClearComparisonAsync();
        await queue.DisposeAsync();
        await draftGate.WaitAsync();
        try { if (!draftLoadFailed || draftDirty) await drafts.SaveAsync(CaptureDraft()); }
        finally { draftGate.Release(); }
        await SaveSettingsAsync();
        try { await CleanupAuditionAsync(); }
        finally { dictationService.Dispose(); provider.Dispose(); shutdown.Dispose(); auditionCleanup.Dispose(); }
    }
}
