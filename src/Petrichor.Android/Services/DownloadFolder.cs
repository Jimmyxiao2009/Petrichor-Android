using Android.Content;
using Android.Provider;
using AndroidUri = Android.Net.Uri;

namespace Petrichor.Mobile.Services;

internal static class DownloadFolder
{
    internal const int RequestCode = 5721;
    private const string TreeKey = "downloadTree", NameKey = "downloadTreeName";
    private const ActivityFlags ReadWrite = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
    private static TaskCompletionSource<bool>? pending;
    private static ContentResolver Resolver => global::Android.App.Application.Context.ContentResolver!;
    internal static string? SelectedTree => Preferences.Get(TreeKey, "") is { Length: > 0 } tree ? tree : null;
    public static string Description => SelectedTree is { } tree
        ? DisplayPath(tree, Preferences.Get(NameKey, "所选文件夹")) : "应用存储";

    public static async Task<bool> ChooseAsync()
    {
        if (pending != null) return false;
        var activity = MainActivity.Instance ?? throw new InvalidOperationException("当前没有可用的窗口。");
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = request;
        try
        {
            using var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ReadWrite | ActivityFlags.GrantPersistableUriPermission | ActivityFlags.GrantPrefixUriPermission);
            if (SelectedTree is { } saved)
                intent.PutExtra(DocumentsContract.ExtraInitialUri, AndroidUri.Parse(saved));
            activity.StartActivityForResult(intent, RequestCode);
            return await request.Task;
        }
        finally { pending = null; }
    }

    internal static void Complete(global::Android.App.Result result, Intent? data)
    {
        var request = pending;
        if (request == null) return;
        if (result != global::Android.App.Result.Ok || data?.Data is not { } uri)
        {
            request.TrySetResult(false);
            return;
        }

        var flags = data.Flags & ReadWrite;
        _ = Task.Run(() =>
        {
            try
            {
                if (flags != ReadWrite) throw new IOException("需要文件夹的读写权限。");
                var id = DocumentsContract.GetTreeDocumentId(uri);
                using var document = DocumentsContract.BuildDocumentUriUsingTree(uri, id)!;
                using var cursor = Resolver.Query(document,
                    [DocumentsContract.Document.ColumnDisplayName, DocumentsContract.Document.ColumnFlags], null, null, null);
                if (cursor?.MoveToFirst() != true ||
                    (cursor.GetInt(1) & (int)DocumentContractFlags.DirSupportsCreate) == 0)
                    throw new IOException("此文件夹无法创建文件。");

                Resolver.TakePersistableUriPermission(uri, ReadWrite);
                Preferences.Set(NameKey, cursor.GetString(0) ?? "所选文件夹");
                Preferences.Set(TreeKey, uri.ToString() ?? throw new IOException("无法读取文件夹地址。"));
                request.TrySetResult(true);
            }
            catch (Exception error)
            {
                request.TrySetException(new IOException("无法保存到此文件夹，请选择可写入的文件夹后重试。", error));
            }
        });
    }

    private static string DisplayPath(string tree, string fallback)
    {
        using var uri = AndroidUri.Parse(tree);
        if (uri?.Authority != "com.android.externalstorage.documents") return fallback;
        try
        {
            var id = DocumentsContract.GetTreeDocumentId(uri);
            if (id?.StartsWith("primary:", StringComparison.OrdinalIgnoreCase) == true)
            {
                var path = id["primary:".Length..];
                return string.IsNullOrEmpty(path) ? "内部存储" : "内部存储 / " + path;
            }
        }
        catch (Java.Lang.IllegalArgumentException) { }
        return fallback;
    }

    public static void UsePrivate()
    {
        Preferences.Remove(TreeKey);
        Preferences.Remove(NameKey);
        // Existing downloads can still point into a previously selected folder.
    }

    public static async Task ExportAsync(string path, string title, string format)
    {
        if (SelectedTree is { } tree) await SaveToFolderAsync(tree, path, title, format);
    }

    internal static async Task<string> SaveToFolderAsync(string savedTree, string path, string title, string format)
    {
        using var tree = AndroidUri.Parse(savedTree)!;
        AndroidUri? file = null;
        try
        {
            var extension = format.ToLowerInvariant() switch
            {
                "flac" => "flac", "mp3" => "mp3", "aac" => "aac",
                "m4a" => "m4a", "ogg" => "ogg", "opus" => "opus", "wav" => "wav", _ => "audio"
            };
            var mime = extension switch
            {
                "mp3" => "audio/mpeg", "m4a" => "audio/mp4", "audio" => "application/octet-stream", _ => "audio/" + extension
            };
            var invalid = Path.GetInvalidFileNameChars();
            var name = new System.Text.StringBuilder();
            var bytes = 0;
            foreach (var rune in title.EnumerateRunes())
            {
                var value = rune.IsAscii && (rune.Value < 32 || rune.Value is '/' or '\\' || invalid.Contains((char)rune.Value)) ? "_" : rune.ToString();
                bytes += System.Text.Encoding.UTF8.GetByteCount(value);
                if (bytes > 200) break;
                name.Append(value);
            }

            using var parent = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
            file = DocumentsContract.CreateDocument(Resolver, parent, mime, name.ToString().Trim() + "." + extension)
                ?? throw new IOException("无法创建文件。");
            await using var output = Resolver.OpenOutputStream(file, "w") ?? throw new IOException("无法写入文件。");
            await using var input = File.OpenRead(path);
            await input.CopyToAsync(output);
            return file.ToString() ?? throw new IOException("无法读取下载文件地址。");
        }
        catch (Exception error)
        {
            if (file?.ToString() is { } location) TryDelete(location);
            throw new IOException("无法写入下载文件夹。请检查文件夹权限和剩余空间后重试。", error);
        }
        finally { file?.Dispose(); }
    }

    internal static void Delete(string location)
    {
        using var file = AndroidUri.Parse(location)!;
        try
        {
            if (!DocumentsContract.DeleteDocument(Resolver, file)) throw new IOException("此文件无法删除。");
        }
        catch (Java.IO.FileNotFoundException) { }
        catch (Exception error) when (error is Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
        {
            throw new IOException("无法删除文件，请重新授权下载文件夹后重试。", error);
        }
    }

    internal static void TryDelete(string location)
    {
        try { Delete(location); }
        catch (Exception error) when (error is IOException or Java.Lang.RuntimeException or Java.IO.IOException) { }
    }
}
