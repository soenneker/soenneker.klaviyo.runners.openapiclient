using Soenneker.Utils.Directory.Abstract;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.Klaviyo.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;

using System;
using System.Buffers;
using System.IO;

using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;

using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.Yaml.Abstract;

namespace Soenneker.Klaviyo.Runners.OpenApiClient.Utils;
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;

    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil,
        IYamlUtil yamlUtil)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;

        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;

        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string? localDirectory = _configuration["Klaviyo:LocalRepositoryPath"];
        string gitDirectory = localDirectory == null ? await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken) : Path.GetFullPath(localDirectory);

        if (!await _fileUtil.Exists(Path.Combine(gitDirectory, "src", Constants.Library, Constants.Library + ".csproj"), cancellationToken))
            throw new InvalidOperationException("The target directory is not a Klaviyo client repository.");

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        string openApiDocumentUrl = _configuration["Klaviyo:ClientGenerationUrl"] ?? "https://raw.githubusercontent.com/klaviyo/openapi/2026-10-15/openapi/stable.json";

        string filePath = await DownloadSpecification(openApiDocumentUrl, targetFilePath, cancellationToken);

        if (!await StartsWithJsonContainer(filePath, cancellationToken))
        {
            string convertedFilePath = Path.Combine(gitDirectory, "openapi.converted.json");
            await _fileUtil.DeleteIfExists(convertedFilePath, cancellationToken: cancellationToken);
            await _yamlUtil.SaveAsJson(filePath, convertedFilePath, cancellationToken: cancellationToken);
            filePath = convertedFilePath;
        }

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(filePath, "KlaviyoOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, cancellationToken).NoSync();
    }

    private async ValueTask<string> DownloadSpecification(string url, string target, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _fileUtil.DeleteIfExists(target, cancellationToken: cancellationToken);
            string? path = await _fileDownloadUtil.Download(url, target, fileExtension: ".json", cancellationToken: cancellationToken);
            if (!string.IsNullOrWhiteSpace(path))
                return path;

            cancellationToken.ThrowIfCancellationRequested();
            if (attempt == maxAttempts)
                throw new InvalidOperationException($"Klaviyo OpenAPI document download failed after {attempt} attempts.");

            _logger.LogWarning("Klaviyo download attempt {Attempt} failed. Retrying.", attempt);
            await Task.Delay(TimeSpan.FromSeconds((1 << attempt) + Random.Shared.NextDouble()), cancellationToken);
        }
    }

    private async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        // Only generated source is replaced; retain project files and build assets.
        foreach (string file in await _directoryUtil.GetFilesByExtension(directoryPath, ".cs", true, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(directoryPath, file);
            if (relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;

            await _fileUtil.Delete(file, cancellationToken: cancellationToken);
        }

        string lockFile = Path.Combine(directoryPath, "kiota-lock.json");
        await _fileUtil.DeleteIfExists(lockFile, cancellationToken: cancellationToken);
    }
    private async ValueTask<bool> StartsWithJsonContainer(string path, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(_fileUtil.OpenRead(path, log: false), bufferSize: 128);
        char[] buffer = ArrayPool<char>.Shared.Rent(128);
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(0, 128), cancellationToken)) != 0)
            {
                ReadOnlySpan<char> text = buffer.AsSpan(0, count).TrimStart();
                if (!text.IsEmpty)
                    return text[0] is '{' or '[';
            }

            return false;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(gitDirectory, "src", Constants.Library, $"{Constants.Library}.csproj");

        await _dotnetUtil.Restore(projFilePath, cancellationToken: cancellationToken);

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", false, cancellationToken: cancellationToken);

        if (!successful)
        {
            throw new InvalidOperationException("The regenerated Klaviyo client did not build.");
        }

        bool shouldPush = bool.TryParse(_configuration["Klaviyo:PushChanges"], out bool pushChanges)
            ? pushChanges : _configuration["Klaviyo:LocalRepositoryPath"] == null;
        if (!shouldPush)
            return;

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, "Automated update", gitHubToken, name, email, cancellationToken);
    }
}

