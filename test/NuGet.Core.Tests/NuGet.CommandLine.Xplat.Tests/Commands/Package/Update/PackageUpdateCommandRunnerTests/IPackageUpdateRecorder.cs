// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable enable

using System.Collections.Generic;
using Moq;
using NuGet.CommandLine.XPlat.Commands.Package.Update;
using NuGet.Common;
using NuGet.ProjectModel;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Update.PackageUpdateCommandRunnerTests;

/// <summary>
/// Receives each package of the batches passed to <see cref="IPackageUpdateIO.UpdatePackages"/>, so tests can verify the
/// update of an individual package.
/// </summary>
internal interface IPackageUpdateRecorder
{
    /// <summary>
    /// Receives a package whose package reference is updated.
    /// </summary>
    void UpdatePackageReference(
        PackageSpec updatedPackageSpec,
        IPackageUpdateIO.RestoreResult restorePreviewResult,
        List<string> packageTfmAliases,
        PackageUpdateCommandRunner.PackageToUpdate package,
        ILogger logger);

    /// <summary>
    /// Receives a package whose central package version is updated because the project pins it transitively.
    /// </summary>
    void UpdateCentralPackageVersion(
        PackageSpec updatedPackageSpec,
        List<string> packageTfmAliases,
        PackageUpdateCommandRunner.PackageToUpdate package);
}

internal static class PackageUpdateRecorder
{
    /// <summary>
    /// Sets up <see cref="IPackageUpdateIO.UpdatePackages"/> on <paramref name="ioMock"/> to forward each package of a batch
    /// to the returned recorder.
    /// </summary>
    public static Mock<IPackageUpdateRecorder> Setup(Mock<IPackageUpdateIO> ioMock)
    {
        var recorderMock = new Mock<IPackageUpdateRecorder>();

        ioMock.Setup(x => x.UpdatePackages(
            It.IsAny<IReadOnlyList<(PackageSpec, IReadOnlyList<PackageUpdateCommandRunner.PackageUpdateResult>)>>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<ILogger>()))
            .Callback((IReadOnlyList<(PackageSpec UpdatedPackageSpec, IReadOnlyList<PackageUpdateCommandRunner.PackageUpdateResult> Packages)> projects, IPackageUpdateIO.RestoreResult restoreResult, ILogger logger) =>
            {
                foreach (var (spec, packages) in projects)
                {
                    foreach (var package in packages)
                    {
                        if (package.TransitivePin)
                        {
                            recorderMock.Object.UpdateCentralPackageVersion(spec, package.TargetFrameworkAliases, package.Package);
                        }
                        else
                        {
                            recorderMock.Object.UpdatePackageReference(spec, restoreResult, package.TargetFrameworkAliases, package.Package, logger);
                        }
                    }
                }
            });

        return recorderMock;
    }
}
