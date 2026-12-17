/*
 * Copyright (c) Microsoft Corporation
 * The Microsoft Corporation licenses this file to you under the MIT license.
 * See the LICENSE file in the project root for more information.
 */

using System;
using ManagedCommon;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using PowerOCR.Core.Ocr;
using Windows.Management.Deployment;

namespace PowerOCR.Services;

/// <summary>
/// Copies the OneOCR binaries from the installed Snipping Tool package to the
/// per-user PowerToys data directory. The binaries are not bundled with PowerToys.
/// </summary>
public sealed partial class OneOcrEngineInstaller : IOneOcrEngineProvider, IDisposable
{
    private const string PackageName = "Microsoft.ScreenSketch";

    private static readonly string[] RequiredFiles =
    {
        "oneocr.dll",
        "oneocr.onemodel",
        "onnxruntime.dll",
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly string _engineDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft",
        "PowerToys",
        "PowerOCR",
        "OneOCR");

    private bool _attempted;
    private bool _available;

    public async Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Logger.LogWarning("OneOCR installation skipped: the current process is not x64.");
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await Task.Run(
                () => EnsureAvailableCore(cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool EnsureAvailableCore(CancellationToken cancellationToken)
    {
        if (_attempted)
        {
            return _available;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? sourceDirectory = FindSourceDirectory(out string? packageVersion);

            if (sourceDirectory is null || packageVersion is null)
            {
                Logger.LogWarning(
                    "Snipping Tool package or its OneOCR binaries were not found. " +
                    "The existing OneOCR installation will be preserved if valid.");

                _available = HasValidEngine(_engineDirectory);
                _attempted = true;
                return _available;
            }

            string versionFile = Path.Combine(_engineDirectory, ".package-version");
            bool versionMatches =
                File.Exists(versionFile)
                && string.Equals(
                    File.ReadAllText(versionFile).Trim(),
                    packageVersion,
                    StringComparison.Ordinal);

            if (versionMatches && HasValidEngine(_engineDirectory))
            {
                _available = true;
                _attempted = true;
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();

            string parentDirectory = Path.GetDirectoryName(_engineDirectory)!;
            Directory.CreateDirectory(parentDirectory);

            string stagingDirectory = Path.Combine(
                parentDirectory,
                "OneOCR-staging-" + Guid.NewGuid().ToString("N"));

            string backupDirectory = Path.Combine(
                parentDirectory,
                "OneOCR-backup-" + Guid.NewGuid().ToString("N"));

            try
            {
                Directory.CreateDirectory(stagingDirectory);

                foreach (string fileName in RequiredFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string sourceFile = Path.Combine(sourceDirectory, fileName);
                    string destinationFile = Path.Combine(stagingDirectory, fileName);
                    File.Copy(sourceFile, destinationFile, overwrite: false);
                }

                File.WriteAllText(
                    Path.Combine(stagingDirectory, ".package-version"),
                    packageVersion);

                if (!HasValidEngine(stagingDirectory))
                {
                    throw new InvalidOperationException(
                        "The staged OneOCR engine is incomplete.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                bool hadPreviousEngine = Directory.Exists(_engineDirectory);

                if (hadPreviousEngine)
                {
                    Directory.Move(_engineDirectory, backupDirectory);
                }

                try
                {
                    Directory.Move(stagingDirectory, _engineDirectory);
                }
                catch
                {
                    if (hadPreviousEngine
                        && !Directory.Exists(_engineDirectory)
                        && Directory.Exists(backupDirectory))
                    {
                        Directory.Move(backupDirectory, _engineDirectory);
                    }

                    throw;
                }

                if (Directory.Exists(backupDirectory))
                {
                    try
                    {
                        Directory.Delete(backupDirectory, recursive: true);
                    }
                    catch (Exception exception)
                    {
                        Logger.LogWarning(
                            $"Could not remove old OneOCR backup: {exception}");
                    }
                }

                Logger.LogInfo(
                    $"OneOCR engine prepared from Snipping Tool version {packageVersion}.");

                _available = true;
                _attempted = true;
                return true;
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.LogError("OneOCR engine preparation failed.", exception);

            _available = HasValidEngine(_engineDirectory);
            _attempted = true;
            return _available;
        }
    }

    private static string? FindSourceDirectory(out string? packageVersion)
    {
        packageVersion = null;

        try
        {
            PackageManager packageManager = new();
            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            string? userSid = identity.User?.Value;

            if (string.IsNullOrWhiteSpace(userSid))
            {
                Logger.LogWarning("Could not determine the current user's SID.");
                return null;
            }

            Logger.LogInfo(
                $"Searching for {PackageName} package for user SID: {userSid}.");

            var package = packageManager
                .FindPackagesForUser(userSid)
                .FirstOrDefault(item =>
                    string.Equals(
                        item.Id.Name,
                        PackageName,
                        StringComparison.OrdinalIgnoreCase));

            if (package is null)
            {
                Logger.LogWarning(
                    $"Package {PackageName} was not found for the current user.");
                return null;
            }

            packageVersion = package.Id.Version.ToString();

            string directory = Path.Combine(
                package.InstalledLocation.Path,
                "SnippingTool");

            Logger.LogInfo(
                $"Found {PackageName}, version {packageVersion}. " +
                $"Snipping Tool directory: {directory}");

            if (!HasValidEngine(directory))
            {
                Logger.LogWarning(
                    $"Snipping Tool package was found, but required OneOCR files are missing: {directory}");
                return null;
            }

            return directory;
        }
        catch (Exception exception)
        {
            Logger.LogError("Could not locate Snipping Tool package.", exception);

            return null;
        }
    }

    private static bool HasValidEngine(string directory)
    {
        return RequiredFiles.All(file =>
        {
            string path = Path.Combine(directory, file);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        });
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}
