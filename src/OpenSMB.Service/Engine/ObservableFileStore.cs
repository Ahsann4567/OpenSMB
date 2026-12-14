using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SMBLibrary;

namespace OpenSMB.Service.Engine;

public sealed class BandwidthBucket
{
    private readonly object _gate = new();
    private long _rateBytesPerSec;
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public void SetLimitMbPerSec(double mbPerSec)
    {
        long bytesPerSec = mbPerSec > 0 ? (long)(mbPerSec * 1024 * 1024) : 0;
        lock (_gate)
        {
            _rateBytesPerSec = bytesPerSec;
            _tokens = bytesPerSec;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public void Consume(int bytes)
    {
        if (bytes <= 0) return;

        int sleepMs = 0;
        lock (_gate)
        {
            long rate = _rateBytesPerSec;
            if (rate <= 0) return;

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (double)(now - _lastTimestamp) / Stopwatch.Frequency;
            _lastTimestamp = now;

            _tokens = Math.Min(rate, _tokens + elapsedSec * rate);
            _tokens -= bytes;

            if (_tokens < 0)
            {
                sleepMs = (int)Math.Clamp(-_tokens / rate * 1000.0, 1, 500);
            }
        }

        if (sleepMs > 0)
        {
            Thread.Sleep(sleepMs);
        }
    }
}

public sealed class TransferStats
{
    private long _totalBytesRead;
    private long _totalBytesWritten;

    public BandwidthBucket ReadLimiter { get; } = new();
    public BandwidthBucket WriteLimiter { get; } = new();

    public long TotalBytesRead => Interlocked.Read(ref _totalBytesRead);
    public long TotalBytesWritten => Interlocked.Read(ref _totalBytesWritten);

    public void UpdateLimits(double maxReadMbPerSec, double maxWriteMbPerSec)
    {
        ReadLimiter.SetLimitMbPerSec(maxReadMbPerSec);
        WriteLimiter.SetLimitMbPerSec(maxWriteMbPerSec);
    }

    public void AddRead(int bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _totalBytesRead, bytes);
            ReadLimiter.Consume(bytes);
        }
    }

    public void AddWritten(int bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _totalBytesWritten, bytes);
            WriteLimiter.Consume(bytes);
        }
    }
}

/// <summary>
/// Wraps an INTFileStore to measure live read/write throughput, enforce optional bandwidth limits,
/// and log file creation, deletion, and rename audit events.
/// </summary>
public sealed class ObservableFileStore : INTFileStore
{
    private readonly string _shareName;
    private readonly string _shareRootPath;
    private readonly INTFileStore _inner;
    private readonly TransferStats _stats;
    private readonly Func<long>? _minFreeDiskBytesProvider;
    private readonly Action<string, string, string>? _onFileAccessed;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<object, (string Path, string User)> _handles = new();
    private long _lastDiskCheckTick;
    private long _cachedFreeBytes = long.MaxValue;
    private long _lastLowDiskLogTick;

    public ObservableFileStore(string shareName, INTFileStore inner, TransferStats stats, ILogger logger)
        : this(shareName, string.Empty, inner, stats, null, logger, null)
    {
    }

    public ObservableFileStore(
        string shareName,
        string shareRootPath,
        INTFileStore inner,
        TransferStats stats,
        Func<long>? minFreeDiskBytesProvider,
        ILogger logger,
        Action<string, string, string>? onFileAccessed = null)
    {
        _shareName = shareName;
        _shareRootPath = shareRootPath;
        _inner = inner;
        _stats = stats;
        _minFreeDiskBytesProvider = minFreeDiskBytesProvider;
        _onFileAccessed = onFileAccessed;
        _logger = logger;
    }

    private bool IsDiskSpaceTooLow(long incomingWriteBytes, string operationPath)
    {
        long minBytes = _minFreeDiskBytesProvider?.Invoke() ?? 0;
        if (minBytes <= 0 || string.IsNullOrWhiteSpace(_shareRootPath))
        {
            return false;
        }

        try
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastDiskCheckTick);
            long freeBytes = Interlocked.Read(ref _cachedFreeBytes);

            if (now - last > 500 || freeBytes - incomingWriteBytes < minBytes + (32L * 1024 * 1024))
            {
                var root = Path.GetPathRoot(_shareRootPath);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady)
                    {
                        freeBytes = drive.AvailableFreeSpace;
                        Interlocked.Exchange(ref _cachedFreeBytes, freeBytes);
                        Interlocked.Exchange(ref _lastDiskCheckTick, now);
                    }
                }
            }

            if (freeBytes - incomingWriteBytes < minBytes)
            {
                long prevLog = Interlocked.Read(ref _lastLowDiskLogTick);
                if (now - prevLog >= 10000 && Interlocked.CompareExchange(ref _lastLowDiskLogTick, now, prevLog) == prevLog)
                {
                    double minGb = minBytes / (1024d * 1024 * 1024);
                    double freeGb = freeBytes / (1024d * 1024 * 1024);
                    _logger.LogWarning(
                        "[DISK] Blocked write to \\{Share}\\{Path} — drive free space ({FreeGb:0.0} GB) is below {MinGb:0} GB protection limit.",
                        _shareName,
                        (operationPath ?? string.Empty).TrimStart('\\', '/'),
                        freeGb,
                        minGb);
                }

                return true;
            }
        }
        catch
        {
            // Never fail I/O because DriveInfo lookup threw unexpectedly
        }

        return false;
    }

    public NTStatus CreateFile(
        out object handle,
        out FileStatus fileStatus,
        string path,
        AccessMask desiredAccess,
        SMBLibrary.FileAttributes fileAttributes,
        ShareAccess shareAccess,
        CreateDisposition createDisposition,
        CreateOptions createOptions,
        SecurityContext securityContext)
    {
        bool requestsWrite =
            createDisposition is CreateDisposition.FILE_CREATE
                or CreateDisposition.FILE_OVERWRITE
                or CreateDisposition.FILE_OVERWRITE_IF
                or CreateDisposition.FILE_SUPERSEDE ||
            desiredAccess.HasFlag(AccessMask.GENERIC_WRITE) ||
            ((uint)desiredAccess & 0x00000006u) != 0; // FILE_WRITE_DATA | FILE_APPEND_DATA

        if (requestsWrite && IsDiskSpaceTooLow(0, path))
        {
            handle = null!;
            fileStatus = FileStatus.FILE_DOES_NOT_EXIST;
            return NTStatus.STATUS_DISK_FULL;
        }

        var status = _inner.CreateFile(
            out handle,
            out fileStatus,
            path,
            desiredAccess,
            fileAttributes,
            shareAccess,
            createDisposition,
            createOptions,
            securityContext);

        if (status == NTStatus.STATUS_SUCCESS && handle is not null)
        {
            var user = string.IsNullOrWhiteSpace(securityContext?.UserName) ? "(Unknown)" : securityContext.UserName;
            var cleanPath = (path ?? string.Empty).TrimStart('\\', '/');
            _handles[handle] = (cleanPath, user);

            if (_onFileAccessed is not null)
            {
                var displayPath = string.IsNullOrEmpty(cleanPath) ? $"\\{_shareName}" : $"\\{_shareName}\\{cleanPath}";
                bool hasRead = desiredAccess.HasFlag(AccessMask.GENERIC_READ) ||
                               ((uint)desiredAccess & 0x00000001u) != 0 ||
                               !requestsWrite;
                string accessLabel = (hasRead && requestsWrite) ? "Read/Write" : requestsWrite ? "Write" : "Read";
                _onFileAccessed(displayPath, accessLabel, user);
            }

            if (fileStatus is FileStatus.FILE_CREATED or FileStatus.FILE_OVERWRITTEN or FileStatus.FILE_SUPERSEDED)
            {
                _logger.LogInformation("[FILE] {Action} \\{Share}\\{Path} by {User}", fileStatus, _shareName, cleanPath, user);
            }
        }

        return status;
    }

    public NTStatus CloseFile(object handle)
    {
        if (handle is not null)
        {
            _handles.TryRemove(handle, out _);
        }

        return _inner.CloseFile(handle!);
    }

    public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
    {
        var status = _inner.ReadFile(out data, handle, offset, maxCount);
        if ((status == NTStatus.STATUS_SUCCESS || status == NTStatus.STATUS_END_OF_FILE) && data is { Length: > 0 })
        {
            _stats.AddRead(data.Length);
        }

        return status;
    }

    public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
    {
        if (data is { Length: > 0 } && IsDiskSpaceTooLow(data.Length, _handles.TryGetValue(handle, out var hInfo) ? hInfo.Path : string.Empty))
        {
            numberOfBytesWritten = 0;
            return NTStatus.STATUS_DISK_FULL;
        }

        var status = _inner.WriteFile(out numberOfBytesWritten, handle, offset, data);
        if (status == NTStatus.STATUS_SUCCESS && numberOfBytesWritten > 0)
        {
            _stats.AddWritten(numberOfBytesWritten);
        }

        return status;
    }

    public NTStatus SetFileInformation(object handle, FileInformation information)
    {
        var status = _inner.SetFileInformation(handle, information);
        if (status == NTStatus.STATUS_SUCCESS && handle is not null && _handles.TryGetValue(handle, out var info))
        {
            if (information is FileDispositionInformation disp && disp.DeletePending)
            {
                _logger.LogInformation("[FILE] Deleted \\{Share}\\{Path} by {User}", _shareName, info.Path, info.User);
            }
            else if (information is FileRenameInformationType2 ren2)
            {
                _logger.LogInformation("[FILE] Renamed \\{Share}\\{OldPath} -> {NewPath} by {User}", _shareName, info.Path, ren2.FileName, info.User);
            }
            else if (information is FileRenameInformationType1 ren1)
            {
                _logger.LogInformation("[FILE] Renamed \\{Share}\\{OldPath} -> {NewPath} by {User}", _shareName, info.Path, ren1.FileName, info.User);
            }
        }

        return status;
    }

    public NTStatus FlushFileBuffers(object handle) => _inner.FlushFileBuffers(handle);
    public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => _inner.LockFile(handle, byteOffset, length, exclusiveLock);
    public NTStatus UnlockFile(object handle, long byteOffset, long length) => _inner.UnlockFile(handle, byteOffset, length);
    public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass) => _inner.QueryDirectory(out result, handle, fileName, informationClass);
    public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass) => _inner.GetFileInformation(out result, handle, informationClass);
    public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass) => _inner.GetFileSystemInformation(out result, informationClass);
    public NTStatus SetFileSystemInformation(FileSystemInformation information) => _inner.SetFileSystemInformation(information);
    public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) => _inner.GetSecurityInformation(out result, handle, securityInformation);
    public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => _inner.SetSecurityInformation(handle, securityInformation, securityDescriptor);
    public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) =>
        _inner.NotifyChange(out ioRequest, handle, completionFilter, watchTree, outputBufferSize, onNotifyChangeCompleted, context);
    public NTStatus Cancel(object ioRequest) => _inner.Cancel(ioRequest);
    public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) =>
        _inner.DeviceIOControl(handle, ctlCode, input, out output, maxOutputLength);
}
