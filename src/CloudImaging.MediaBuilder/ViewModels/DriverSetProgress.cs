using System.ComponentModel;
using System.Runtime.CompilerServices;
using CloudImaging.Contracts.Models.Drivers;

namespace CloudImaging.MediaBuilder.ViewModels;

/// <summary>Where a chosen driver set is while a USB drive is prepared.</summary>
public enum DriverSetProgressState
{
    /// <summary>Not downloaded yet.</summary>
    Waiting,

    /// <summary>Its files are downloading.</summary>
    Downloading,

    /// <summary>Downloaded and verified, not on the drive yet.</summary>
    Downloaded,

    /// <summary>Its files are being copied to the drive.</summary>
    Copying,

    /// <summary>On the drive.</summary>
    Copied,
}

/// <summary>A chosen driver set in the progress card.</summary>
/// <param name="modelName">Model name.</param>
/// <param name="releaseName">Windows release name.</param>
public sealed class DriverSetProgressRow(string modelName, string releaseName) : INotifyPropertyChanged
{
    private DriverSetProgressState _state;
    private string _statusText = "Waiting";

    /// <summary>Model name.</summary>
    public string ModelName { get; } = modelName;

    /// <summary>Windows release name.</summary>
    public string ReleaseName { get; } = releaseName;

    /// <summary>Where the set is.</summary>
    public DriverSetProgressState State
    {
        get => _state;
        private set
        {
            if (_state != value)
            {
                _state = value;
                Changed();
            }
        }
    }

    /// <summary>The state in words, with the amount done while the set is in progress.</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText != value)
            {
                _statusText = value;
                Changed();
            }
        }
    }

    internal void Show(DriverSetProgressState state, string text)
    {
        State = state;
        StatusText = text;
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The chosen driver sets on their way to the USB drive. Files are downloaded and copied set by
/// set, in the order the sets are listed, and a file several sets share only once, so the bytes
/// done so far tell how far each set is.
/// </summary>
public sealed class DriverSetProgress
{
    private readonly IReadOnlyList<MediaBuilderDriverSet> _sets;
    private readonly Dictionary<string, (long Start, long Size)> _files = new(StringComparer.OrdinalIgnoreCase);
    private List<List<string>> _setFiles = [];
    private long _bytes;

    /// <param name="sets">The chosen sets, in the order they are listed.</param>
    public DriverSetProgress(IReadOnlyList<MediaBuilderDriverSet> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        _sets = sets;
        Rows = [.. sets.Select(s => new DriverSetProgressRow(s.ModelName, s.ReleaseName))];
    }

    /// <summary>One row per chosen set.</summary>
    public IReadOnlyList<DriverSetProgressRow> Rows { get; }

    /// <summary>Bytes of all files, shared files once.</summary>
    public long TotalBytes { get; private set; }

    /// <summary>The set in progress, for example "HP EliteBook 840 G11 (2 of 3)"; null when none is.</summary>
    public string? Detail { get; private set; }

    /// <summary>How much is done, for example "1.6 of 7.1 GB".</summary>
    public string Amount => DriverSetSelection.FormatAmount(_bytes, TotalBytes);

    /// <summary>
    /// Puts the linked files in the order they are downloaded and copied, and works out which
    /// files belong to which set. A set whose files no longer match the links changed after the
    /// list was loaded, so the files the list does not know count for it too.
    /// </summary>
    /// <param name="linked">The distinct files the service linked.</param>
    /// <returns>The files, set by set.</returns>
    public IReadOnlyList<MediaBuilderDriverFile> Plan(IReadOnlyList<MediaBuilderDriverFile> linked)
    {
        ArgumentNullException.ThrowIfNull(linked);
        var byHash = new Dictionary<string, MediaBuilderDriverFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in linked)
        {
            byHash.TryAdd(file.Sha256, file);
        }

        var listed = _sets.SelectMany(s => s.Files).Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unlisted = byHash.Keys.Where(hash => !listed.Contains(hash)).ToList();
        _setFiles = [.. _sets.Select(set =>
        {
            var files = set.Files.Select(f => f.Sha256).Where(byHash.ContainsKey);
            if (set.Files.Any(f => !byHash.ContainsKey(f.Sha256)))
            {
                files = files.Concat(unlisted);
            }

            return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        })];

        var ordered = new List<MediaBuilderDriverFile>();
        foreach (var hash in _setFiles.SelectMany(files => files).Concat(byHash.Keys))
        {
            if (!_files.ContainsKey(hash))
            {
                var file = byHash[hash];
                _files[hash] = (TotalBytes, file.SizeBytes);
                TotalBytes += file.SizeBytes;
                ordered.Add(file);
            }
        }

        return ordered;
    }

    /// <summary>Shows the download of the planned files, <paramref name="bytes"/> into it.</summary>
    /// <param name="bytes">Bytes downloaded so far.</param>
    public void ShowDownload(long bytes) =>
        Show(bytes, (DriverSetProgressState.Waiting, "Waiting"), (DriverSetProgressState.Downloading, "Downloading"), (DriverSetProgressState.Downloaded, "Downloaded"));

    /// <summary>Shows the copy of the planned files to the drive, <paramref name="bytes"/> into it.</summary>
    /// <param name="bytes">Bytes copied so far.</param>
    public void ShowCopy(long bytes) =>
        Show(bytes, (DriverSetProgressState.Downloaded, "Downloaded"), (DriverSetProgressState.Copying, "Copying"), (DriverSetProgressState.Copied, "Copied"));

    private void Show(long bytes, (DriverSetProgressState State, string Text) waiting, (DriverSetProgressState State, string Text) active, (DriverSetProgressState State, string Text) done)
    {
        if (_setFiles.Count != _sets.Count)
        {
            // Nothing is planned yet, so nothing has moved.
            return;
        }

        _bytes = Math.Clamp(bytes, 0, TotalBytes);
        Detail = null;
        for (var i = 0; i < _sets.Count; i++)
        {
            var total = _setFiles[i].Sum(hash => _files[hash].Size);
            var progress = _setFiles[i].Sum(hash => Math.Clamp(_bytes - _files[hash].Start, 0, _files[hash].Size));
            if (progress >= total)
            {
                Rows[i].Show(done.State, done.Text);
            }
            else if (Detail is null)
            {
                // The first set not done yet is the one being worked on; the files come set by set.
                Detail = $"{_sets[i].ModelName} ({i + 1} of {_sets.Count})";
                Rows[i].Show(active.State, $"{active.Text} {DriverSetSelection.FormatAmount(progress, total)}");
            }
            else
            {
                Rows[i].Show(waiting.State, waiting.Text);
            }
        }
    }
}
