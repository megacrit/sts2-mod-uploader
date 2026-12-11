using System.Net;

namespace ModUploader;

public static class StatusCommand
{
    /// <summary>
    /// Where the review service lives. Setting STS2_MOD_REVIEW_URL overrides it and is how we point
    /// a build at a test deployment.
    /// </summary>
    private const string ServiceAddress = "https://modstatus.megacrit.com";

    private const string ServiceAddressVariable = "STS2_MOD_REVIEW_URL";

    /// <summary>The file next to mod_id.txt that holds the hash of the last upload's files.</summary>
    private const string UploadedContentFile = "uploaded_content.txt";

    public static async Task<int> Status(DirectoryInfo? workspaceDirectory, ulong? itemIdArg)
    {
        // We need the workspace even when the ID is given because the service files each upload
        // under a hash of its files.
        if (workspaceDirectory == null)
        {
            Log.Error("The workspace must be specified: the status is looked up by the files that were uploaded from it.");
            return 1;
        }

        ulong? modId = itemIdArg ?? await ReadModId(workspaceDirectory);

        if (modId == null)
        {
            return 1;
        }

        // Use the hash we wrote down at the last upload if there is one. Otherwise hash the content
        // folder as it is now. That only finds the upload if nothing has changed since.
        string? contentKey = await ReadUploadedContentKey(workspaceDirectory);
        bool fromFolder = contentKey == null;

        if (contentKey == null)
        {
            DirectoryInfo contentDirectory = new(Path.Combine(workspaceDirectory.FullName, "content"));

            if (!contentDirectory.Exists)
            {
                Log.Error("There is no content directory in the workspace!");
                return 1;
            }

            contentKey = ContentKey.FromDirectory(contentDirectory);

            if (contentKey == null)
            {
                Log.Error("The status can't be looked up because the content directory holds a symbolic link.");
                return 1;
            }
        }

        Uri? service = ServiceUri();

        if (service == null)
        {
            Log.Error($"This build doesn't know where the review service is. Set {ServiceAddressVariable} to its https address.");
            return 1;
        }

        ReviewAnswer? answer = await Ask(service, modId.Value, contentKey);

        if (answer == null)
        {
            Log.Warn("Could not reach the review service. Your upload isn't affected; try again later.");
            return ReviewStatus.ExitCode(ReviewState.Unreadable);
        }

        Log.Info($"Workshop item {modId.Value}, {(fromFolder ? "the files in the content folder" : "your last upload from this workspace")}:");

        foreach (string line in ReviewStatus.Describe(answer.Value))
        {
            Log.Info(line);
        }

        if (answer.Value.State == ReviewState.NotSeen && fromFolder)
        {
            Log.Info("The status was looked up by the files in your content folder. That only finds your upload if they haven't changed since.");
        }

        return ReviewStatus.ExitCode(answer.Value.State);
    }

    /// <summary>Tells the author after an upload that the status command exists.</summary>
    public static void PrintHintAfterUpload(DirectoryInfo workspaceDirectory)
    {
        if (ServiceUri() == null)
        {
            return;
        }

        Log.Info("Uploads are checked before players can download them. To see how this one did, run:");
        Log.Info($"  ModUploader status -w \"{workspaceDirectory.FullName}\"");
    }

    /// <summary>
    /// Writes the hash of what was just uploaded next to mod_id.txt. The review service files the
    /// upload under that hash and the status command uses it to find the upload later.
    /// </summary>
    public static void RememberUpload(DirectoryInfo workspaceDirectory, string? contentKey)
    {
        string path = Path.Combine(workspaceDirectory.FullName, UploadedContentFile);

        try
        {
            if (contentKey == null)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllText(path, contentKey + Environment.NewLine);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Couldn't write {UploadedContentFile}; the status command will go by the content folder instead.");
        }
    }

    private static async Task<string?> ReadUploadedContentKey(DirectoryInfo workspaceDirectory)
    {
        FileInfo file = new(Path.Combine(workspaceDirectory.FullName, UploadedContentFile));

        if (!file.Exists)
        {
            return null;
        }

        string text = (await File.ReadAllTextAsync(file.FullName)).Trim();

        // Ignore anything that isn't a hash so a hand-edited file can't change where we ask.
        return text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? text : null;
    }

    private static async Task<ulong?> ReadModId(DirectoryInfo workspaceDirectory)
    {
        FileInfo modIdFile = new(Path.Combine(workspaceDirectory.FullName, "mod_id.txt"));

        if (!modIdFile.Exists)
        {
            Log.Error("No mod_id.txt found in the workspace! Specify the ID using the id argument instead");
            return null;
        }

        string modIdStr = (await File.ReadAllTextAsync(modIdFile.FullName)).Trim();

        if (!ulong.TryParse(modIdStr, out ulong parsedModId))
        {
            Log.Error("Tried to read mod ID from mod_id.txt, but the text could not be parsed as a mod ID!");
            return null;
        }

        return parsedModId;
    }

    private static Uri? ServiceUri()
    {
        string? address = Environment.GetEnvironmentVariable(ServiceAddressVariable);

        if (string.IsNullOrWhiteSpace(address))
        {
            address = ServiceAddress;
        }

        // https only because the answer decides what we tell the author.
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return uri;
    }

    /// <summary>
    /// Asks the service about one upload. Null means we couldn't reach it. We send the item ID and
    /// the hash of its files and nothing else: no Steam ID and no cookies. We don't follow redirects.
    /// </summary>
    private static async Task<ReviewAnswer?> Ask(Uri service, ulong itemId, string contentKey)
    {
        using HttpClientHandler handler = new() { AllowAutoRedirect = false, UseCookies = false };
        using HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(10) };

        Uri address = new(service, $"/v1/{itemId}-{contentKey}.json");

        try
        {
            using HttpResponseMessage response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return ReviewStatus.NotSeen;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            await using Stream body = await response.Content.ReadAsStreamAsync();
            byte[] buffer = new byte[ReviewStatus.MaxAnswerBytes + 1];
            int read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);

            if (read > ReviewStatus.MaxAnswerBytes)
            {
                return ReviewStatus.Unreadable;
            }

            return ReviewStatus.Parse(System.Text.Encoding.UTF8.GetString(buffer, 0, read), itemId);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
