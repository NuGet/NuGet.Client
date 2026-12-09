// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

namespace NuGet.ProjectManagement
{
    /// <summary>
    /// Controls script execution for a package operation.
    /// </summary>
    public enum PackageScriptBehavior
    {
        /// <summary>Stops the operation if an applicable install.ps1 or uninstall.ps1 is present.</summary>
        Fail,
        /// <summary>Continues the operation without running package scripts.</summary>
        Skip,
        /// <summary>Runs install.ps1 and uninstall.ps1 without implicitly running init.ps1.</summary>
        Run,
        /// <summary>Runs install.ps1 and uninstall.ps1, initializing packages before applicable install.ps1 scripts.</summary>
        RunWithInit
    }
}
