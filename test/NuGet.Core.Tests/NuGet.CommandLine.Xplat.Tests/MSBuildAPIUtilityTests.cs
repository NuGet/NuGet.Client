// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Locator;
using NuGet.CommandLine.XPlat;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.ProjectModel;
using NuGet.Test.Utility;
using NuGet.Versioning;
using Xunit;
using Project = Microsoft.Build.Evaluation.Project;

namespace NuGet.CommandLine.Xplat.Tests
{
    public class MSBuildAPIUtilityTests
    {
        static MSBuildAPIUtilityTests()
        {
            MSBuildLocator.RegisterDefaults();
        }
        [PlatformFact(Platform.Windows)]
        public void GetDirectoryBuildPropsRootElementWhenItExists_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
	<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            // Act
            var result = MSBuildAPIUtility.GetDirectoryBuildPropsRootElement(project);

            // Assert
            Assert.Equal(Path.Combine(testDirectory, "Directory.Packages.props"), result.FullPath);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageReferenceIntoProjectFileWhenItemGroupDoesNotExist_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
<TargetFramework>net6.0</TargetFramework>
</PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            // Creating an item group in the project
            var itemGroup = MSBuildAPIUtility.CreateItemGroup(project, null);

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("1.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            msObject.AddPackageReferenceIntoItemGroupCPM(project, itemGroup, libraryDependency);
            project.Save();

            // Assert
            string updatedProjectFile = File.ReadAllText(Path.Combine(testDirectory, "projectA.csproj"));
            Assert.Contains(@$"<PackageReference Include=""X"" />", updatedProjectFile);
            Assert.DoesNotContain(@$"<Version = ""1.0.0"" />", updatedProjectFile);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageReferenceIntoProjectFileWhenItemGroupDoesExist_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
<TargetFramework>net6.0</TargetFramework>
</PropertyGroup>
<ItemGroup>
<PackageReference Include=""Y"" />
</ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);
            var logger = new TestLogger();
            var msObject = new MSBuildAPIUtility(logger: logger, virtualProjectBuilder: null);
            // Getting all the item groups in a given project
            var itemGroups = MSBuildAPIUtility.GetItemGroups(project);
            // Getting an existing item group that has package reference(s)
            var itemGroup = MSBuildAPIUtility.GetItemGroup(itemGroups, "PackageReference", condition: null);

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("1.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            msObject.AddPackageReferenceIntoItemGroupCPM(project, itemGroup, libraryDependency);
            project.Save();

            // Assert
            string updatedProjectFile = File.ReadAllText(Path.Combine(testDirectory, "projectA.csproj"));
            Assert.Contains(@$"<PackageReference Include=""X"" />", updatedProjectFile);
            Assert.DoesNotContain(@$"<Version = ""1.0.0"" />", updatedProjectFile);
            Assert.Contains(string.Format(Strings.Info_AddPkgCPM, "X", project.FullPath, project.GetPropertyValue("DirectoryPackagesPropsPath")), logger.InformationMessages);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageVersionIntoPropsFileWhenItemGroupDoesNotExist_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange Directory.Packages.props file
            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
	<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            // Add item group to Directory.Packages.props
            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            var directoryBuildPropsRootElement = MSBuildAPIUtility.GetDirectoryBuildPropsRootElement(project);
            var propsItemGroup = directoryBuildPropsRootElement.AddItemGroup();

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("1.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            msObject.AddPackageVersionIntoPropsItemGroup(propsItemGroup, libraryDependency);
            // Save the updated props file.
            directoryBuildPropsRootElement.Save();

            // Assert
            Assert.Contains(@$"<ItemGroup>
    <PackageVersion Include=""X"" Version=""1.0.0"" />
  </ItemGroup>", File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props")));
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageVersionIntoPropsFileWhenItemGroupExists_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange Directory.Packages.props file
            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
    <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
	<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
    <ItemGroup>
    <PackageReference Include=""X"" />
    </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            // Get existing item group from Directory.Packages.props
            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            var directoryBuildPropsRootElement = MSBuildAPIUtility.GetDirectoryBuildPropsRootElement(project);
            var propsItemGroup = MSBuildAPIUtility.GetItemGroup(directoryBuildPropsRootElement.ItemGroups, "PackageVersion", condition: null);

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "Y",
                        versionRange: VersionRange.Parse("1.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            msObject.AddPackageVersionIntoPropsItemGroup(propsItemGroup, libraryDependency);
            // Save the updated props file
            directoryBuildPropsRootElement.Save();

            // Assert
            Assert.Contains(@$"<PackageVersion Include=""Y"" Version=""1.0.0"" />", File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props")));
        }

        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersionInPropsFileWhenItExists_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange Directory.Packages.props file
            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
    <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
	<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
    <ItemGroup>
    <PackageReference Include=""X"" />
    </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            // Get package version if it already exists in the props file. Returns null if there is no matching package version.
            ProjectItem packageVersionInProps = project.Items.LastOrDefault(i => i.ItemType == "PackageVersion" && i.EvaluatedInclude.Equals("X"));

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("2.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            MSBuildAPIUtility.UpdatePackageVersion(new SaveableProject { Project = project }, packageVersionInProps, "2.0.0");

            // Assert
            Assert.Equal(projectContent, File.ReadAllText(Path.Combine(testDirectory, "projectA.csproj")));
            string updatedPropsFile = File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props"));
            Assert.Contains(@$"<PackageVersion Include=""X"" Version=""2.0.0"" />", updatedPropsFile);
            Assert.DoesNotContain(@$"<PackageVersion Include=""X"" Version=""1.0.0"" />", updatedPropsFile);
        }

        [PlatformFact(Platform.Windows)]
        public void UpdateVersionOverrideInPropsFileWhenItExists_Success()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            // Having more than 1 node spins up multiple msbuild.exe instances to run builds in parallel
                            // However, these targets complete so quickly that the added overhead makes it take longer
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange Directory.Packages.props file
            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
    <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net6.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include=""X"" VersionOverride=""3.0.0"" />
  </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            // Get package version if it already exists in the props file. Returns null if there is no matching package version.
            ProjectItem packageVersionInProps = project.Items.LastOrDefault(i => i.ItemType == "PackageReference" && i.EvaluatedInclude.Equals("X"));

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("3.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package)
            };

            // Act
            MSBuildAPIUtility.UpdateVersionOverride(new SaveableProject { Project = project }, packageVersionInProps, "3.0.0");

            // Assert
            Assert.Equal(projectContent, File.ReadAllText(Path.Combine(testDirectory, "projectA.csproj")));
            string updatedPropsFile = File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props"));
            Assert.Contains(@$"<PackageVersion Include=""X"" Version=""1.0.0"" />", updatedPropsFile);
            Assert.DoesNotContain(@$"<PackageVersion Include=""X"" VersionOverride=""3.0.0"" />", updatedPropsFile);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageReference_WithCPMEnabled_AddsPackageVersionToProps()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsFile =
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
		<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                    name: "X",
                    versionRange: VersionRange.Parse("1.0.0"),
                    typeConstraint: LibraryDependencyTarget.Package)
            };

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.AddPackageReference(projectPath, libraryDependency, noVersion: false);

            // Assert
            string updatedProjectFile = File.ReadAllText(projectPath);
            string updatedPropsFile = File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props"));

            // .csproj should contain versionless PackageReference
            Assert.Contains(@"<PackageReference Include=""X""", updatedProjectFile);
            Assert.DoesNotContain("Version=", updatedProjectFile);

            // Directory.Packages.props should contain PackageVersion with version
            Assert.Contains(@"<PackageVersion Include=""X"" Version=""1.0.0""", updatedPropsFile);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageReference_WithoutCPM_AddsVersionedPackageReference()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
		<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                    name: "X",
                    versionRange: VersionRange.Parse("1.0.0"),
                    typeConstraint: LibraryDependencyTarget.Package)
            };

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.AddPackageReference(projectPath, libraryDependency, noVersion: false);

            // Assert
            string updatedProjectFile = File.ReadAllText(projectPath);

            // .csproj should contain PackageReference with version
            Assert.Contains(@"<PackageReference Include=""X"" Version=""1.0.0""", updatedProjectFile);
        }

        /// <summary>
        /// A project without CPM references different versions of a package in conditional item groups. Updating the
        /// package for one target framework only changes the item that applies to that target framework, and doesn't
        /// add or flatten references.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithoutCPM_ConditionalReferencesWithDifferentVersions_UpdatesOnlyGivenFramework()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
    </PropertyGroup>
    <ItemGroup Condition=""'$(TargetFramework)' == 'netstandard2.0'"">
        <PackageReference Include=""X"" Version=""6.3.4"" />
    </ItemGroup>
    <ItemGroup Condition=""'$(TargetFramework)' == 'net8.0'"">
        <PackageReference Include=""X"" Version=""6.14.3"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "7.0.0"), ["netstandard2.0"], isAllFrameworks: false);

            // Assert
            string expectedProjectContent = projectContent.Replace(@"Version=""6.3.4""", @"Version=""7.0.0""");
            File.ReadAllText(projectPath).Should().Be(expectedProjectContent);
        }

        /// <summary>
        /// A project with CPM gets a package's version from a property that has a different definition per target framework,
        /// like dotnet/roslyn's NuGet package references. Updating each target framework to a different version changes
        /// the property definition that applies to each target framework, and keeps the property reference in the
        /// PackageVersion item.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_VersionFromConditionalProperty_UpdatesPropertyDefinitionPerFramework()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsFile =
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
        <XVersion Condition=""'$(TargetFramework)' == 'net8.0'"">6.14.3</XVersion>
        <XVersion Condition=""'$(XVersion)' == ''"">6.3.4</XVersion>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""$(XVersion)"" />
    </ItemGroup>
</Project>";
            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath, propsFile);

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "6.15.0"), ["netstandard2.0"], isAllFrameworks: false);
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "7.0.0"), ["net8.0"], isAllFrameworks: false);

            // Assert
            XDocument propsDocument = XDocument.Load(propsPath);
            propsDocument.Descendants("XVersion")
                .Select(e => (e.Attribute("Condition")?.Value, e.Value))
                .Should().Equal(
                    ("'$(TargetFramework)' == 'net8.0'", "7.0.0"),
                    ("'$(XVersion)' == ''", "6.15.0"));
            propsDocument.Descendants("PackageVersion").Single().Attribute("Version").Value.Should().Be("$(XVersion)");
            File.ReadAllText(projectPath).Should().Be(projectContent);
        }

        /// <summary>
        /// A project with CPM gets the versions of two packages from the same property. Updating the packages to different
        /// versions using the same <see cref="MSBuildAPIUtility"/> sets the property to the highest of the versions,
        /// regardless of the order of the updates.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_PropertySharedByPackages_KeepsHighestVersion()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var propsPath = WriteSharedVersionPropertyProps(testDirectory);
            var projectPath = WriteProjectReferencingXAndY(testDirectory);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("Y", "1.5.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            XDocument propsDocument = XDocument.Load(propsPath);
            propsDocument.Descendants("SharedVersion").Single().Value.Should().Be("2.0.0");
            propsDocument.Descendants("PackageVersion").Select(e => e.Attribute("Version").Value)
                .Should().Equal("$(SharedVersion)", "$(SharedVersion)");
        }

        /// <summary>
        /// A project with CPM gets the versions of two packages from the same property. A separate update operation, using
        /// a different <see cref="MSBuildAPIUtility"/>, can set the property to a lower version than a previous operation.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_PropertySharedByPackages_SeparateOperationCanSetLowerVersion()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var propsPath = WriteSharedVersionPropertyProps(testDirectory);
            var projectPath = WriteProjectReferencingXAndY(testDirectory);

            // Act
            new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null)
                .UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);
            new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null)
                .UpdatePackageReference(projectPath, CreateLibraryDependency("Y", "1.5.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            XDocument.Load(propsPath).Descendants("SharedVersion").Single().Value.Should().Be("1.5.0");
        }

        private static string WriteSharedVersionPropertyProps(string directory)
        {
            var propsPath = Path.Combine(directory, "Directory.Packages.props");
            File.WriteAllText(propsPath,
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
        <SharedVersion>1.0.0</SharedVersion>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""$(SharedVersion)"" />
        <PackageVersion Include=""Y"" Version=""$(SharedVersion)"" />
    </ItemGroup>
</Project>");
            return propsPath;
        }

        private static string WriteProjectReferencingXAndY(string directory)
        {
            var projectPath = Path.Combine(directory, "projectA.csproj");
            File.WriteAllText(projectPath,
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" />
        <PackageReference Include=""Y"" />
    </ItemGroup>
</Project>");
            return projectPath;
        }

        /// <summary>
        /// A project without CPM gets a package's version from a property, which gets its value from another property.
        /// Updating the package changes the property definition that has the literal version, and keeps both property
        /// references.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithoutCPM_VersionFromPropertyChain_UpdatesLiteralPropertyDefinition()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
        <SharedVersion>1.0.0</SharedVersion>
        <XVersion>$(SharedVersion)</XVersion>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""$(XVersion)"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["netstandard2.0", "net8.0"], isAllFrameworks: true);

            // Assert
            string expectedProjectContent = projectContent.Replace(">1.0.0<", ">2.0.0<");
            File.ReadAllText(projectPath).Should().Be(expectedProjectContent);
        }

        /// <summary>
        /// A project without CPM gets a package's version from a property whose value isn't a literal version. The property
        /// can't be updated, so the package reference's version is replaced with the literal version.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithoutCPM_VersionFromNonLiteralProperty_ReplacesPackageReferenceVersion()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
        <XMajorVersion>1</XMajorVersion>
        <XVersion>$(XMajorVersion).0.0</XVersion>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""$(XVersion)"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            string expectedProjectContent = projectContent.Replace(@"Version=""$(XVersion)""", @"Version=""2.0.0""");
            File.ReadAllText(projectPath).Should().Be(expectedProjectContent);
        }

        /// <summary>
        /// A project with CPM specifies a package's version by <c>VersionOverride</c>, and a targets file imported after the
        /// project updates metadata of all package references, like dotnet/roslyn does. Updating the package changes the
        /// <c>VersionOverride</c> in the project file and leaves the targets file unchanged.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_VersionOverrideAndItemUpdateInTargets_UpdatesVersionOverride()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"),
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");

            string targetsContent =
@"<Project>
    <ItemGroup>
        <PackageReference Update=""@(PackageReference)"" PrivateAssets=""all"" />
    </ItemGroup>
</Project>";
            var targetsPath = Path.Combine(testDirectory, "Directory.Build.targets");
            File.WriteAllText(targetsPath, targetsContent);

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" VersionOverride=""1.5.0"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            File.ReadAllText(projectPath).Should().Be(projectContent.Replace(@"VersionOverride=""1.5.0""", @"VersionOverride=""2.0.0"""));
            File.ReadAllText(targetsPath).Should().Be(targetsContent);
        }

        /// <summary>
        /// A project with CPM references a package with an ID whose casing differs from the package's canonical ID. Updating
        /// the package using the canonical ID updates the existing PackageVersion item instead of adding another one.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_PackageIdCasingDiffers_UpdatesExistingPackageVersion()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath,
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""Contoso.SDK.Tools"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""Contoso.SDK.Tools"" />
    </ItemGroup>
</Project>";
            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("Contoso.Sdk.Tools", "2.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            XDocument.Load(propsPath).Descendants("PackageVersion")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("Contoso.SDK.Tools", "2.0.0"));
            File.ReadAllText(projectPath).Should().Be(projectContent);
        }

        /// <summary>
        /// Two projects with CPM don't reference a package, but pin it transitively with a <c>PackageVersion</c> item that
        /// they share. Updating the central package version for both projects, to different versions, sets the shared item
        /// to the highest version, and doesn't add package references to the projects.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdateCentralPackageVersion_SharedPackageVersion_KeepsHighestVersionAndAddsNoPackageReference()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath,
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
        <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
</Project>";
            var projectAPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectAPath, projectContent);
            var projectBPath = Path.Combine(testDirectory, "projectB.csproj");
            File.WriteAllText(projectBPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdateCentralPackageVersion(projectAPath, "x", VersionRange.Parse("1.2.0"), ["net8.0"]);
            msObject.UpdateCentralPackageVersion(projectBPath, "X", VersionRange.Parse("1.1.0"), ["net8.0"]);

            // Assert
            XDocument.Load(propsPath).Descendants("PackageVersion")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "1.2.0"));
            File.ReadAllText(projectAPath).Should().Be(projectContent);
            File.ReadAllText(projectBPath).Should().Be(projectContent);
        }

        /// <summary>
        /// A project with CPM gets package versions from a <c>Directory.Packages.props</c> file that has blank lines, comments,
        /// and a trailing new line. Updating a package version defined by an item and a package version defined by a property
        /// changes only the versions, and preserves the blank lines, comments and trailing new line of the file.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_WithCPM_PropsFileFormatting_IsPreserved()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string propsContent =
                "<Project>\r\n" +
                "\r\n" +
                "  <!-- Central package management -->\r\n" +
                "  <PropertyGroup>\r\n" +
                "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
                "\r\n" +
                "    <YVersion>1.0.0</YVersion>\r\n" +
                "  </PropertyGroup>\r\n" +
                "\r\n" +
                "  <ItemGroup>\r\n" +
                "    <PackageVersion Include=\"X\" Version=\"1.0.0\" />\r\n" +
                "    <PackageVersion Include=\"Y\" Version=\"$(YVersion)\" />\r\n" +
                "  </ItemGroup>\r\n" +
                "\r\n" +
                "</Project>\r\n";
            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath, propsContent);

            var projectPath = WriteProjectReferencingXAndY(testDirectory);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            File.ReadAllText(propsPath).Should().Be(propsContent
                .Replace("Version=\"1.0.0\"", "Version=\"2.0.0\"")
                .Replace("<YVersion>1.0.0</YVersion>", "<YVersion>3.0.0</YVersion>"));
        }

        /// <summary>
        /// A multi-targeting project with CPM updates several packages in one batch: a package whose version comes from a
        /// property with a different definition per target framework, a package that only one target framework references,
        /// and a package that the project pins transitively. Each property definition and <c>PackageVersion</c> item that
        /// applies to a target framework is updated, the target framework without a reference gets a conditional package
        /// reference, and no package reference is added for the transitively pinned package.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_WithCPM_MultiplePackagesAndFrameworks_UpdatesAllInOneBatch()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath,
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
        <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
        <XVersion Condition=""'$(TargetFramework)' == 'net8.0'"">6.14.3</XVersion>
        <XVersion Condition=""'$(XVersion)' == ''"">6.3.4</XVersion>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""$(XVersion)"" />
        <PackageVersion Include=""Y"" Version=""1.0.0"" />
        <PackageVersion Include=""Z"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");

            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath,
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" />
    </ItemGroup>
    <ItemGroup Condition=""'$(TargetFramework)' == 'net8.0'"">
        <PackageReference Include=""Y"" />
    </ItemGroup>
</Project>");

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageVersions(projectPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "7.0.0"), ["netstandard2.0", "net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "2.0.0"), ["netstandard2.0", "net8.0"], IsAllFrameworks: true),
                new CentralPackageVersionUpdate("Z", VersionRange.Parse("1.5.0"), ["net8.0"]),
            ]);

            // Assert
            XDocument propsDocument = XDocument.Load(propsPath);
            propsDocument.Descendants("XVersion").Select(e => e.Value).Should().Equal("7.0.0", "7.0.0");
            propsDocument.Descendants("PackageVersion")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "$(XVersion)"), ("Y", "2.0.0"), ("Z", "1.5.0"));

            XDocument projectDocument = XDocument.Load(projectPath);
            projectDocument.Descendants("PackageReference")
                .Select(e => (e.Attribute("Include").Value, e.Parent.Attribute("Condition")?.Value))
                .Should().BeEquivalentTo(new[]
                {
                    ("X", (string)null),
                    ("Y", "'$(TargetFramework)' == 'net8.0'"),
                    ("Y", "'$(TargetFramework)' == 'netstandard2.0'"),
                });
        }

        /// <summary>
        /// A project references a package with a version from a property that is defined in
        /// <c>obj\projectA.csproj.nuget.g.props</c>, which MSBuild imports from the project extensions path and restore
        /// generates. Updating the package sets the version on the package reference and leaves the generated file unchanged.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageReference_VersionPropertyInProjectExtensionFile_UpdatesPackageReference()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            Directory.CreateDirectory(Path.Combine(testDirectory, "obj"));
            var generatedPropsPath = Path.Combine(testDirectory, "obj", "projectA.csproj.nuget.g.props");
            string generatedPropsContent =
@"<Project>
    <PropertyGroup>
        <XVersion>1.0.0</XVersion>
    </PropertyGroup>
</Project>";
            File.WriteAllText(generatedPropsPath, generatedPropsContent);

            var projectPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectPath,
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""$(XVersion)"" />
    </ItemGroup>
</Project>");

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageReference(projectPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            File.ReadAllText(generatedPropsPath).Should().Be(generatedPropsContent);
            XDocument.Load(projectPath).Descendants("PackageReference")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "2.0.0"));
        }

        /// <summary>
        /// Three projects with CPM share a <c>Directory.Packages.props</c> file that has blank lines and comments. Their
        /// evaluations are prepared in batches of the given size, so some projects are evaluated before the edits made for the
        /// projects updated before them. Each project updates a package version item and a package version property to a
        /// different version. The shared definitions keep the highest version written to them, and the formatting of the file
        /// is preserved, as when the projects are evaluated one at a time.
        /// </summary>
        [PlatformTheory(Platform.Windows)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(64)]
        public void UpdatePackageVersions_WithPreparedEvaluations_SharedPropsFile_KeepsHighestVersionsAndFormatting(int batchSize)
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string propsContent =
                "<Project>\r\n" +
                "\r\n" +
                "  <!-- Central package management -->\r\n" +
                "  <PropertyGroup>\r\n" +
                "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
                "\r\n" +
                "    <YVersion>1.0.0</YVersion>\r\n" +
                "  </PropertyGroup>\r\n" +
                "\r\n" +
                "  <ItemGroup>\r\n" +
                "    <PackageVersion Include=\"X\" Version=\"1.0.0\" />\r\n" +
                "    <PackageVersion Include=\"Y\" Version=\"$(YVersion)\" />\r\n" +
                "  </ItemGroup>\r\n" +
                "\r\n" +
                "</Project>\r\n";
            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath, propsContent);

            string projectAPath = WriteProjectReferencingXAndY(Directory.CreateDirectory(Path.Combine(testDirectory, "A")).FullName);
            string projectBPath = WriteProjectReferencingXAndY(Directory.CreateDirectory(Path.Combine(testDirectory, "B")).FullName);
            string projectCPath = WriteProjectReferencingXAndY(Directory.CreateDirectory(Path.Combine(testDirectory, "C")).FullName);
            string projectContent = File.ReadAllText(projectAPath);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null)
            {
                EditingEvaluationBatchSize = batchSize
            };

            // Act
            msObject.PrepareEditingEvaluations([(projectAPath, "net8.0"), (projectBPath, "net8.0"), (projectCPath, "net8.0")]);
            msObject.UpdatePackageVersions(projectAPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);
            msObject.UpdatePackageVersions(projectBPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "1.5.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.5.0"), ["net8.0"], IsAllFrameworks: true),
            ]);
            msObject.UpdatePackageVersions(projectCPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.5.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            File.ReadAllText(propsPath).Should().Be(propsContent
                .Replace("Version=\"1.0.0\"", "Version=\"2.5.0\"")
                .Replace("<YVersion>1.0.0</YVersion>", "<YVersion>3.5.0</YVersion>"));
            File.ReadAllText(projectAPath).Should().Be(projectContent);
            File.ReadAllText(projectBPath).Should().Be(projectContent);
            File.ReadAllText(projectCPath).Should().Be(projectContent);
        }

        /// <summary>
        /// Two projects with CPM reference a package that has no <c>PackageVersion</c> item in the
        /// <c>Directory.Packages.props</c> file they share, and their evaluations are prepared in the same batch. Updating the
        /// package in the first project adds a <c>PackageVersion</c> item, which changes the structure of the file that the
        /// prepared evaluation of the second project evaluated, so the second project is evaluated again and updates the added
        /// item instead of adding another one.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_WithPreparedEvaluations_PackageVersionAddedByEarlierProject_UpdatesAddedItem()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var propsPath = Path.Combine(testDirectory, "Directory.Packages.props");
            File.WriteAllText(propsPath,
@"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""Y"" />
    </ItemGroup>
</Project>";
            var projectAPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectAPath, projectContent);
            var projectBPath = Path.Combine(testDirectory, "projectB.csproj");
            File.WriteAllText(projectBPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.PrepareEditingEvaluations([(projectAPath, "net8.0"), (projectBPath, "net8.0")]);
            msObject.UpdatePackageReference(projectAPath, CreateLibraryDependency("Y", "2.0.0"), ["net8.0"], isAllFrameworks: true);
            msObject.UpdatePackageReference(projectBPath, CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            XDocument.Load(propsPath).Descendants("PackageVersion")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "1.0.0"), ("Y", "3.0.0"));
            File.ReadAllText(projectAPath).Should().Be(projectContent);
            File.ReadAllText(projectBPath).Should().Be(projectContent);
        }

        /// <summary>
        /// Two projects are prepared for editing in the same batch, and the second one has invalid XML. Updating the first
        /// project succeeds, and the error of the second project is thrown when the second project is updated.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_WithPreparedEvaluations_InvalidProject_ThrowsWhenProjectIsUpdated()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            var projectAPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectAPath,
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>");
            var projectBPath = Path.Combine(testDirectory, "projectB.csproj");
            File.WriteAllText(projectBPath, "<Project");

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.PrepareEditingEvaluations([(projectAPath, "net8.0"), (projectBPath, "net8.0")]);
            msObject.UpdatePackageReference(projectAPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);
            Action updateB = () => msObject.UpdatePackageReference(projectBPath, CreateLibraryDependency("X", "2.0.0"), ["net8.0"], isAllFrameworks: true);

            // Assert
            XDocument.Load(projectAPath).Descendants("PackageReference")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "2.0.0"));
            updateB.Should().Throw<InvalidOperationException>().WithMessage($"*{projectBPath}*");
        }

        private static LibraryDependency CreateLibraryDependency(string packageId, string version)
        {
            return new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                    name: packageId,
                    versionRange: VersionRange.Parse(version),
                    typeConstraint: LibraryDependencyTarget.Package)
            };
        }

        [Fact]
        public void GetListOfProjectsFromPathArgument_WithProjectFile_ReturnsCorrectPaths()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var net8 = NuGetFramework.Parse("net8.0");

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);

            projectA.Save();

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            var projectList = msObject.GetListOfProjectsFromPathArgument(projectA.ProjectPath);

            // Assert
            Assert.Equal(projectList.Count(), 1);
            Assert.Contains(projectA.ProjectPath, projectList);
        }

        [Fact]
        public void GetListOfProjectsFromPathArgument_WithProjectDirectory_ReturnsCorrectPaths()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var net8 = NuGetFramework.Parse("net8.0");

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);

            projectA.Save();

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            var projectList = msObject.GetListOfProjectsFromPathArgument(Path.GetDirectoryName(projectA.ProjectPath));

            // Assert
            Assert.Equal(projectList.Count(), 1);
            Assert.Contains(projectA.ProjectPath, projectList);
        }

        [Fact]
        public void GetListOfProjectsFromPathArgument_WithSolutionFile_ReturnsCorrectPaths()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            var projectB = SimpleTestProjectContext.CreateNETCore("b", pathContext.SolutionRoot, net8);

            solution.Projects.Add(projectA);
            solution.Projects.Add(projectB);
            solution.Create();

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            var projectList = msObject.GetListOfProjectsFromPathArgument(Path.GetDirectoryName(solution.SolutionPath));

            // Assert
            Assert.Equal(projectList.Count(), 2);
            Assert.Contains(projectA.ProjectPath, projectList);
            Assert.Contains(projectB.ProjectPath, projectList);
        }

        [Fact]
        public void GetListOfProjectsFromPathArgument_WithSolutionDirectory_ReturnsCorrectPaths()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            var projectB = SimpleTestProjectContext.CreateNETCore("b", pathContext.SolutionRoot, net8);

            solution.Projects.Add(projectA);
            solution.Projects.Add(projectB);
            solution.Create();

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            var projectList = msObject.GetListOfProjectsFromPathArgument(pathContext.SolutionRoot);

            // Assert
            Assert.Equal(projectList.Count(), 2);
            Assert.Contains(projectA.ProjectPath, projectList);
            Assert.Contains(projectB.ProjectPath, projectList);
        }

        [Fact]
        public void GetProjectsFromSolution_WithSolutionFile_ReturnsCorrectAbsolutePaths()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            var projectB = SimpleTestProjectContext.CreateNETCore("b", pathContext.SolutionRoot, net8);

            solution.Projects.Add(projectA);
            solution.Projects.Add(projectB);
            solution.Create();

            // Act
            var projectList = MSBuildAPIUtility.GetProjectsFromSolution(solution.SolutionPath);

            // Assert
            projectList.Count().Should().Be(2);
            projectList.Should().Contain(projectA.ProjectPath);
            projectList.Should().Contain(projectB.ProjectPath);
            Path.IsPathRooted(projectList.First()).Should().BeTrue();
            Path.IsPathRooted(projectList.Last()).Should().BeTrue();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GetProjectsFromSolution_WithSolutionFilter_ReturnsFilteredProjects(bool useSlnx)
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot, useSlnx);
            var tfm = FrameworkConstants.CommonFrameworks.NetStandard20;

            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, tfm);
            var projectB = SimpleTestProjectContext.CreateNETCore("b", pathContext.SolutionRoot, tfm);

            solution.Projects.Add(projectA);
            solution.Projects.Add(projectB);
            solution.Create();

            var slnfContents = $$"""
                {
                    "solution": {
                        "path": "solution.{{(useSlnx ? "slnx" : "sln")}}",
                        "projects": [
                            "a\\a.csproj"
                        ]
                    }
                }
                """;
            var slnfPath = Path.Combine(pathContext.SolutionRoot, "filter.slnf");
            File.WriteAllText(slnfPath, slnfContents);

            // Act
            var projectList = MSBuildAPIUtility.GetProjectsFromSolution(slnfPath);

            // Assert
            projectList.Should().BeEquivalentTo([projectA.ProjectPath]);
        }

        [Theory]
        [InlineData("X.sln", "Y.sln")]
        [InlineData("A.csproj", "B.csproj")]
        [InlineData("X.sln", "A.csproj")]
        [InlineData()]
        [InlineData("random.txt")]
        public void GetListOfProjectsFromPathArgument_WithDirectoryWithInvalidNumberOfSolutionsOrProjects_ThrowsException(params string[] directoryFiles)
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);

            foreach (var filename in directoryFiles)
            {
                var filePath = Path.Combine(pathContext.SolutionRoot, filename);
                File.Create(filePath);
            }

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act & Assert
            Assert.Throws<ArgumentException>(() => msObject.GetListOfProjectsFromPathArgument(pathContext.SolutionRoot));
        }

        [Fact]
        public void GetResolvedVersions_WithAPackageInDirectoryBuildProps_GetsVersion()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");
            string targetAlias = net8.GetShortFolderName();
            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            solution.Projects.Add(projectA);
            solution.Create();

            var projectOptions = new ProjectOptions();

            var BuildPropsFile =
@$"<Project>
    <ItemGroup>
    <GlobalPackageReference Include=""myPackage"" Version=""1.1.1"" />
  </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "Directory.Build.props"), BuildPropsFile);

            File.WriteAllText(
                Path.Combine(pathContext.SolutionRoot, "Directory.Packages.props"),
                @$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
</Project>");

            var project = Project.FromFile(projectA.ProjectPath, projectOptions);
            var lockFile = new LockFile
            {
                Version = 3,
                Targets = new List<LockFileTarget>
                {
                    new LockFileTarget()
                    {
                        TargetFramework = net8,
                        TargetAlias = targetAlias,
                        Libraries = new List<LockFileTargetLibrary>
                        {
                            new LockFileTargetLibrary()
                            {
                                Name = "myPackage",
                                Version = new NuGetVersion("1.2.3")
                            }
                        }
                    }
                },

                PackageSpec = new PackageSpec(new[]
                {
                    new TargetFrameworkInformation
                    {
                        FrameworkName = net8,
                        TargetAlias = targetAlias,
                        Dependencies =
                        [
                            new LibraryDependency
                            {
                                LibraryRange = new LibraryRange("myPackage")
                            }
                        ]
                    }
                })
                {
                    Version = new NuGetVersion("1.0.0"),
                    RestoreMetadata = new ProjectRestoreMetadata
                    {
                        CentralPackageVersionsEnabled = true
                    }
                }
            };

            // Act
            var result = MSBuildAPIUtility.GetResolvedVersions(project: project, new List<string>(), lockFile, false);

            // Assert
            var version = result.First().TopLevelPackages.First().OriginalRequestedVersion;
            Assert.Equal("1.1.1", version);
        }

        [Fact]
        public void GetResolvedVersions_WithPackageReferenceCasingDifferentFromAssetsFile_GetsVersion()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");
            string targetAlias = net8.GetShortFolderName();
            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            projectA.AddPackageToAllFrameworks(new SimpleTestPackageContext("myPackage", "1.1.1"));
            solution.Projects.Add(projectA);
            solution.Create();

            var project = Project.FromFile(projectA.ProjectPath, new ProjectOptions());
            var lockFile = new LockFile
            {
                Version = 3,
                Targets =
                [
                    new LockFileTarget
                    {
                        TargetFramework = net8,
                        TargetAlias = targetAlias,
                        Libraries =
                        [
                            new LockFileTargetLibrary
                            {
                                Name = "myPackage",
                                Version = new NuGetVersion("1.1.1")
                            }
                        ]
                    }
                ],
                PackageSpec = new PackageSpec(
                [
                    new TargetFrameworkInformation
                    {
                        FrameworkName = net8,
                        TargetAlias = targetAlias,
                        Dependencies =
                        [
                            new LibraryDependency
                            {
                                LibraryRange = new LibraryRange("MYPACKAGE")
                            }
                        ]
                    }
                ])
            };

            // Act
            var result = MSBuildAPIUtility.GetResolvedVersions(project, new List<string>(), lockFile, transitive: false);

            // Assert
            var package = Assert.Single(Assert.Single(result).TopLevelPackages);
            Assert.Equal("myPackage", package.Name);
            Assert.Equal("1.1.1", package.OriginalRequestedVersion);
        }

        [Fact]
        public void GetResolvedVersions_WithAPackageInDirectoryPackageProps_GetsVersion()
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();
            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot);
            var net8 = NuGetFramework.Parse("net8.0");
            string targetAlias = net8.GetShortFolderName();
            var projectA = SimpleTestProjectContext.CreateNETCore("a", pathContext.SolutionRoot, net8);
            solution.Projects.Add(projectA);
            solution.Create();

            var projectOptions = new ProjectOptions();

            var PackagePropsFile =
@$"<Project>
    <PropertyGroup>
      <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
    <GlobalPackageReference Include=""myPackage"" Version=""1.1.1"" />
  </ItemGroup>
</Project>";
            File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "Directory.Packages.props"), PackagePropsFile);

            var project = Project.FromFile(projectA.ProjectPath, projectOptions);
            var lockFile = new LockFile
            {
                Version = 3,
                Targets = new List<LockFileTarget>
                {
                    new LockFileTarget()
                    {
                        TargetFramework = net8,
                        TargetAlias = targetAlias,
                        Libraries = new List<LockFileTargetLibrary>
                        {
                            new LockFileTargetLibrary()
                            {
                                Name = "myPackage",
                                Version = new NuGetVersion("1.2.3")
                            }
                        }
                    }
                },

                PackageSpec = new PackageSpec(new[]
                {
                    new TargetFrameworkInformation
                    {
                        FrameworkName = net8,
                        TargetAlias = targetAlias,
                        Dependencies =
                        [
                            new LibraryDependency
                            {
                                LibraryRange = new LibraryRange("myPackage")
                            }
                        ]
                    }
                })
                {
                    Version = new NuGetVersion("1.0.0"),
                    RestoreMetadata = new ProjectRestoreMetadata
                    {
                        CentralPackageVersionsEnabled = true
                    }
                }
            };

            // Act
            var result = MSBuildAPIUtility.GetResolvedVersions(project: project, new List<string>(), lockFile, false);

            // Assert
            var version = result.First().TopLevelPackages.First().OriginalRequestedVersion;
            Assert.Equal("1.1.1", version);
        }

        [PlatformFact(Platform.Windows)]
        public void AddPackageVersionIntoPropsFile_WithDevelopmentDependency_DoesNotAddPrivateAssets()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();
            var projectCollection = new ProjectCollection(
                            globalProperties: null,
                            remoteLoggers: null,
                            loggers: null,
                            toolsetDefinitionLocations: ToolsetDefinitionLocations.Default,
                            maxNodeCount: 1,
                            onlyLogCriticalEvents: false,
                            loadProjectsReadOnly: false);

            var projectOptions = new ProjectOptions
            {
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
                ProjectCollection = projectCollection
            };

            // Arrange Directory.Packages.props file
            var propsFile =
@$"<Project>
    <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "Directory.Packages.props"), propsFile);

            // Arrange project file
            string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
	<PropertyGroup>
	<TargetFramework>net6.0</TargetFramework>
	</PropertyGroup>
</Project>";
            File.WriteAllText(Path.Combine(testDirectory, "projectA.csproj"), projectContent);
            var project = Project.FromFile(Path.Combine(testDirectory, "projectA.csproj"), projectOptions);

            // Add item group to Directory.Packages.props
            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            var directoryBuildPropsRootElement = MSBuildAPIUtility.GetDirectoryBuildPropsRootElement(project);
            var propsItemGroup = directoryBuildPropsRootElement.AddItemGroup();

            // Create a library dependency that simulates a development dependency (PrivateAssets=all)
            var libraryDependency = new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                        name: "X",
                        versionRange: VersionRange.Parse("1.0.0"),
                        typeConstraint: LibraryDependencyTarget.Package),
                SuppressParent = LibraryIncludeFlags.All,
                IncludeType = LibraryIncludeFlags.All & ~(LibraryIncludeFlags.Compile | LibraryIncludeFlags.Runtime | LibraryIncludeFlags.BuildTransitive)
            };

            // Act
            msObject.AddPackageVersionIntoPropsItemGroup(propsItemGroup, libraryDependency);
            directoryBuildPropsRootElement.Save();

            // Assert - PackageVersion should only have Version, not PrivateAssets or IncludeAssets
            string propsContent = File.ReadAllText(Path.Combine(testDirectory, "Directory.Packages.props"));
            Assert.Contains(@$"<PackageVersion Include=""X"" Version=""1.0.0"" />", propsContent);
            Assert.DoesNotContain("PrivateAssets", propsContent);
            Assert.DoesNotContain("IncludeAssets", propsContent);
        }
    }
}
