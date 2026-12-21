using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwitchSubscriberPictures.Core.Abstractions;
using TwitchSubscriberPictures.Core.Models;

namespace TwitchSubscriberPictures.Core.Services;

public sealed class PhotoSyncEngine
{
    private readonly IAppLogger _logger;

    public PhotoSyncEngine(IAppLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ReconciliationResult> ReconcileAsync(
        IReadOnlyCollection<ActiveSubscriber> activeSubscribers,
        string allPhotosPath,
        string activePhotosPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeSubscribers);

        if (string.IsNullOrWhiteSpace(allPhotosPath))
        {
            throw new ArgumentException("AllPhotos path is required.", nameof(allPhotosPath));
        }

        if (string.IsNullOrWhiteSpace(activePhotosPath))
        {
            throw new ArgumentException("ActivePhotos path is required.", nameof(activePhotosPath));
        }

        // Stale-photo cleanup deletes every unmatched file in ActivePhotos. If both
        // settings point at the same folder that would delete master photos, so
        // refuse to run instead of touching any file.
        if (IsSameDirectory(allPhotosPath, activePhotosPath))
        {
            throw new InvalidOperationException(
                "AllPhotos and ActivePhotos must be different folders. " +
                "Photo sync was skipped so that no master photo is deleted.");
        }

        var snapshot = activeSubscribers.ToArray();

        return await Task.Run(() => ReconcileCore(snapshot, allPhotosPath, activePhotosPath), cancellationToken)
            .ConfigureAwait(false);
    }

    private ReconciliationResult ReconcileCore(
        IReadOnlyCollection<ActiveSubscriber> activeSubscribers,
        string allPhotosPath,
        string activePhotosPath)
    {
        var statuses = new List<SubscriberPhotoStatus>(activeSubscribers.Count);
        var errors = new List<string>();
        var activeFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var allPhotosAvailable = Directory.Exists(allPhotosPath);
        if (!allPhotosAvailable)
        {
            _logger.Log(AppLogLevel.Warning, $"AllPhotos folder does not exist: {allPhotosPath}");
        }

        if (!Directory.Exists(activePhotosPath))
        {
            try
            {
                Directory.CreateDirectory(activePhotosPath);
            }
            catch (Exception ex)
            {
                var message = $"Could not create ActivePhotos folder {activePhotosPath}: {ex.Message}";
                _logger.Log(AppLogLevel.Error, message);
                errors.Add(message);
            }
        }

        foreach (var subscriber in activeSubscribers)
        {
            try
            {
                var source = FindSourcePhoto(allPhotosPath, subscriber.UserLogin, subscriber.UserName);
                if (source is null)
                {
                    statuses.Add(new SubscriberPhotoStatus(
                        subscriber.UserLogin,
                        subscriber.UserName,
                        IsMissingPhoto: true));
                    continue;
                }

                activeFileNames.Add(Path.GetFileNameWithoutExtension(source));
                var destination = Path.Combine(activePhotosPath, Path.GetFileName(source));
                CopyPhoto(source, destination);
                statuses.Add(new SubscriberPhotoStatus(
                    subscriber.UserLogin,
                    subscriber.UserName,
                    IsMissingPhoto: false));
            }
            catch (Exception ex)
            {
                var message = $"Could not sync photo for {subscriber.UserLogin}: {ex.Message}";
                _logger.Log(AppLogLevel.Error, message);
                errors.Add(message);

                // The subscriber is still active, so a failed lookup or copy must
                // not make the cleanup remove the photo that is already there.
                activeFileNames.Add(subscriber.UserLogin);
                activeFileNames.Add(subscriber.UserName);
                statuses.Add(new SubscriberPhotoStatus(
                    subscriber.UserLogin,
                    subscriber.UserName,
                    IsMissingPhoto: true));
            }
        }

        // With AllPhotos unreachable (for example a disconnected drive) every photo
        // looks missing. Keep the current ActivePhotos instead of emptying it.
        if (allPhotosAvailable)
        {
            RemoveStaleActivePhotos(activePhotosPath, activeFileNames, errors);
        }

        return new ReconciliationResult(statuses, errors);
    }

    // File.Copy also copies attributes. A hidden copy would be skipped by the
    // cleanup forever and a read-only one could not be replaced or deleted.
    private static void CopyPhoto(string source, string destination)
    {
        if (File.Exists(destination))
        {
            File.SetAttributes(destination, FileAttributes.Normal);
        }

        File.Copy(source, destination, overwrite: true);
        File.SetAttributes(destination, FileAttributes.Normal);
    }

    private string? FindSourcePhoto(string allPhotosPath, string login, string displayName)
    {
        var loginMatch = FindFirstMatch(allPhotosPath, login, "login");
        if (loginMatch is not null)
        {
            return loginMatch;
        }

        if (string.IsNullOrWhiteSpace(displayName) || !IsSafeFileName(displayName))
        {
            return null;
        }

        var displayNameMatch = FindFirstMatch(allPhotosPath, displayName, "display name");
        if (displayNameMatch is not null)
        {
            _logger.Log(
                AppLogLevel.Info,
                $"No login-name photo found for '{login}'. Using display-name fallback: {Path.GetFileName(displayNameMatch)}");
        }

        return displayNameMatch;
    }

    private string? FindFirstMatch(string allPhotosPath, string name, string matchKind)
    {
        if (!Directory.Exists(allPhotosPath) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        // The search pattern alone is too loose: "bob.*" also matches
        // "bob.old.png", and on Windows legacy 8.3 short names can match as well.
        // Only accept files whose name without extension is exactly the name.
        var matches = Directory
            .EnumerateFiles(allPhotosPath, name + ".*", SearchOption.TopDirectoryOnly)
            .Where(path => string.Equals(
                Path.GetFileNameWithoutExtension(path),
                name,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetExtension, StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
        {
            return null;
        }

        if (matches.Count > 1)
        {
            _logger.Log(
                AppLogLevel.Warning,
                $"Multiple files found for {matchKind} '{name}'. Using first match: {Path.GetFileName(matches[0])}");
        }

        return matches[0];
    }

    private static bool IsSafeFileName(string name)
    {
        return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
               name.IndexOfAny(WildcardChars) < 0 &&
               name is not "." and not "..";
    }

    private static readonly char[] WildcardChars = { '*', '?' };

    public static bool IsSameDirectory(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
        {
            return false;
        }

        try
        {
            var normalizedFirst = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first.Trim()));
            var normalizedSecond = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second.Trim()));
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(normalizedFirst, normalizedSecond, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Explorer and other tools drop files such as desktop.ini or Thumbs.db into
    // folders. They are not subscriber photos, so cleanup leaves them alone.
    private static bool IsHiddenOrSystem(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RemoveStaleActivePhotos(
        string activePhotosPath,
        IReadOnlySet<string> activeFileNames,
        ICollection<string> errors)
    {
        if (!Directory.Exists(activePhotosPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(activePhotosPath, "*", SearchOption.TopDirectoryOnly))
        {
            var login = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(login) || activeFileNames.Contains(login) || IsHiddenOrSystem(file))
            {
                continue;
            }

            try
            {
                File.Delete(file);
                _logger.Log(AppLogLevel.Info, $"Removed inactive subscriber photo: {Path.GetFileName(file)}");
            }
            catch (Exception ex)
            {
                var message = $"Could not remove inactive subscriber photo {Path.GetFileName(file)}: {ex.Message}";
                _logger.Log(AppLogLevel.Error, message);
                errors.Add(message);
            }
        }
    }
}
