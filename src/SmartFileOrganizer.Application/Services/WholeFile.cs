namespace SmartFileOrganizer.Application.Services;

/// <summary>
/// Writes a file whole or not at all: the content goes into a file beside it, which then takes its place. A crash, a full
/// disk or a cancelled run leaves the earlier file as it was.
/// </summary>
public static class WholeFile
{
    public static async Task<T> WriteAsync<T>(string path, Func<FileStream, Task<T>> write)
    {
        // A linked settings file stays a link; its target is replaced.
        var target = Path.GetFullPath((File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName : null) ?? path);
        var partial = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            T result;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            // The new file is as private as the one it replaces (settings may hold a key).
            if (!OperatingSystem.IsWindows() && File.Exists(target)) options.UnixCreateMode = File.GetUnixFileMode(target);
            await using (var stream = new FileStream(partial, options))
            {
                result = await write(stream);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(partial, target, overwrite: true);
                    return result;
                }
                // Windows refuses while somebody reads the earlier file (the reload of the settings, a virus scanner).
                catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(50);
                }
            }
        }
        catch
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>As <see cref="File.WriteAllTextAsync(string, string, CancellationToken)"/>: UTF-8 without BOM.</summary>
    public static Task WriteTextAsync(string path, string text, CancellationToken ct = default) =>
        WriteAsync(path, async stream =>
        {
            await stream.WriteAsync(new System.Text.UTF8Encoding(false).GetBytes(text), ct);
            return true;
        });
}
