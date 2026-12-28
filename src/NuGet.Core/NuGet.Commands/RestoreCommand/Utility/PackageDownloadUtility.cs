// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NuGet.Common;
using NuGet.LibraryModel;
using NuGet.Versioning;

namespace NuGet.Commands
{
    /// <summary>
    /// Reads the metadata of PackageDownload items.
    /// </summary>
    public static class PackageDownloadUtility
    {
        private static readonly Regex PropertyNamePattern = new(@"\A[A-Za-z_][A-Za-z0-9_-]*\z");

        // MSBuild does not allow these element names as property names.
        private static readonly HashSet<string> ReservedElementNames = new(StringComparer.Ordinal)
        {
            "VisualStudioProject", "Target", "PropertyGroup", "Output", "ItemGroup", "UsingTask",
            "ProjectExtensions", "OnError", "ImportGroup", "Choose", "When", "Otherwise"
        };

        /// <summary>
        /// Creates one download dependency for each version of a PackageDownload item.
        /// </summary>
        /// <param name="id">The package ID.</param>
        /// <param name="versions">The Version metadata. It contains one or more exact versions, separated by semicolons.</param>
        /// <param name="generatePathProperty">The GeneratePathProperty metadata.</param>
        /// <param name="pathPropertyNames">The GeneratePathPropertyName metadata. It contains one property name for each version, in the same order.</param>
        /// <exception cref="ArgumentException">The metadata is not valid.</exception>
        public static IEnumerable<DownloadDependency> Parse(string id, string? versions, string? generatePathProperty, string? pathPropertyNames)
        {
            string[] versionValues = MSBuildStringUtility.Split(versions);
            if (versionValues.Length == 0)
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_NoVersion, id));
            }

            bool generatePathProperties = MSBuildStringUtility.IsTrue(generatePathProperty);
            string[] names = MSBuildStringUtility.Split(pathPropertyNames);
            if (names.Length > 0 && !generatePathProperties)
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_PathPropertyRequiresOptIn, id));
            }

            // With one version, the name is optional. With more than one version, each version needs its own name.
            bool useDefaultName = generatePathProperties && names.Length == 0 && versionValues.Length == 1;
            if (generatePathProperties && !useDefaultName && names.Length != versionValues.Length)
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_PathPropertyCount, id, versionValues.Length, names.Length));
            }

            var downloads = new List<DownloadDependency>(versionValues.Length);
            var versionsWithPathProperty = new HashSet<NuGetVersion>();
            for (int i = 0; i < versionValues.Length; i++)
            {
                VersionRange version = VersionRange.Parse(versionValues[i]);
                if (!IsExactVersion(version))
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_OnlyExactVersionsAreAllowed, id, version.OriginalString));
                }

                string? name = null;
                if (generatePathProperties)
                {
                    if (!versionsWithPathProperty.Add(version.MinVersion!))
                    {
                        throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_DuplicatePathPropertyVersion, id, version.MinVersion));
                    }

                    name = useDefaultName ? GetDefaultPathPropertyName(id) : names[i];
                }

                downloads.Add(new DownloadDependency(id, version) { PathPropertyName = name });
            }

            return downloads;
        }

        internal static bool IsExactVersion(VersionRange version)
        {
            return version.HasLowerAndUpperBounds && version.MinVersion.Equals(version.MaxVersion);
        }

        private static string GetDefaultPathPropertyName(string id)
        {
            return "PkgDownload" + id.Replace('.', '_');
        }

        /// <summary>
        /// Checks that MSBuild accepts the name as a property name.
        /// </summary>
        /// <remarks>
        /// MSBuild uses the prefix 'MSBuild' for its reserved properties, so names with this prefix are not valid.
        /// </remarks>
        internal static bool IsValidPathPropertyName(string name)
        {
            return PropertyNamePattern.IsMatch(name) &&
                !name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) &&
                !ReservedElementNames.Contains(name);
        }
    }
}
