// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.IO;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace NuGet.PackageManagement.PowerShellCmdlets
{
    public sealed class PowerShellPackageInitScript
    {
        internal PowerShellPackageInitScript(PackageIdentity identity, string installPath)
        {
            if (!Path.IsPathRooted(installPath))
            {
                throw new ArgumentException("The package install path must be rooted.", nameof(installPath));
            }

            Identity = identity;
            InstallPath = installPath;
            FullName = Path.GetFullPath(Path.Combine(installPath, "tools", "init.ps1"));
        }

        public string Id => Identity.Id;
        public NuGetVersion Version => Identity.Version;
        public string FullName { get; }

        internal PackageIdentity Identity { get; }
        internal string InstallPath { get; }
    }
}
