// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NuGet.LibraryModel;
using Xunit;

namespace NuGet.Commands.Test
{
    public class PackageDownloadUtilityTests
    {
        private const string PackageId = "Example.Tool";

        [Theory]
        [InlineData(null)]
        [InlineData("false")]
        public void Parse_WithoutGeneratePathProperty_ReturnsDownloadsWithoutPathPropertyName(string? generatePathProperty)
        {
            DownloadDependency[] downloads = PackageDownloadUtility.Parse(PackageId, "[1.0.0];[2.0.0]", generatePathProperty, pathPropertyNames: null).ToArray();

            downloads.Select(download => download.VersionRange.OriginalString).Should().Equal("[1.0.0]", "[2.0.0]");
            downloads.Should().OnlyContain(download => download.PathPropertyName == null);
        }

        [Fact]
        public void Parse_WithOneVersionAndNoName_UsesDefaultPathPropertyName()
        {
            DownloadDependency download = PackageDownloadUtility.Parse(PackageId, "[1.0.0]", "true", null).Single();

            download.PathPropertyName.Should().Be("PkgDownloadExample_Tool");
        }

        [Fact]
        public void Parse_WithNames_AssignsNamesToVersionsInOrder()
        {
            DownloadDependency[] downloads = PackageDownloadUtility.Parse(PackageId, "[2.0.0]; [1.0.0]", "true", "ToolCurrent; ToolRollback").ToArray();

            downloads.Select(download => (download.VersionRange.OriginalString, download.PathPropertyName))
                .Should().Equal(("[2.0.0]", "ToolCurrent"), ("[1.0.0]", "ToolRollback"));
        }

        [Theory]
        [InlineData(" ")]
        [InlineData(";")]
        public void Parse_WithNoVersion_Throws(string versions)
        {
            Action parse = () => PackageDownloadUtility.Parse(PackageId, versions, "true", null);

            parse.Should().Throw<ArgumentException>()
                .WithMessage(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_NoVersion, PackageId));
        }

        [Fact]
        public void Parse_WithNamesAndGeneratePathPropertyFalse_Throws()
        {
            Action parse = () => PackageDownloadUtility.Parse(PackageId, "[1.0.0]", "false", "ToolCurrent");

            parse.Should().Throw<ArgumentException>()
                .WithMessage(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_PathPropertyRequiresOptIn, PackageId));
        }

        [Theory]
        [InlineData("[1.0.0];[2.0.0]", null, 2, 0)]
        [InlineData("[1.0.0];[2.0.0];[3.0.0]", "ToolCurrent;;ToolRollback", 3, 2)]
        [InlineData("[1.0.0]", "ToolCurrent;ToolRollback", 1, 2)]
        public void Parse_WithWrongNumberOfNames_Throws(string versions, string? names, int versionCount, int nameCount)
        {
            Action parse = () => PackageDownloadUtility.Parse(PackageId, versions, "true", names);

            parse.Should().Throw<ArgumentException>()
                .WithMessage(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_PathPropertyCount, PackageId, versionCount, nameCount));
        }

        [Fact]
        public void Parse_WithSameVersionTwice_Throws()
        {
            Action parse = () => PackageDownloadUtility.Parse(PackageId, "[1.0];[1.0.0]", "true", "ToolCurrent;ToolRollback");

            parse.Should().Throw<ArgumentException>()
                .WithMessage(string.Format(CultureInfo.CurrentCulture, Strings.Error_PackageDownload_DuplicatePathPropertyVersion, PackageId, "1.0.0"));
        }
    }
}
