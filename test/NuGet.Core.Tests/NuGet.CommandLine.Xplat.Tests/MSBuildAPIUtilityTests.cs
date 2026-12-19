// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
        /// Three projects with CPM share a <c>Directory.Packages.props</c> file that has blank lines and comments, and are updated
        /// in one batch. Each project updates a package version item and a package version property to a different version. The
        /// shared definitions keep the highest version written to them, and the formatting of the file is preserved.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_MultipleProjects_SharedPropsFile_KeepsHighestVersionsAndFormatting()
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

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageVersions(
            [
                (projectAPath,
                [
                    new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                    new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true),
                ]),
                (projectBPath,
                [
                    new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "1.5.0"), ["net8.0"], IsAllFrameworks: true),
                    new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.5.0"), ["net8.0"], IsAllFrameworks: true),
                ]),
                (projectCPath,
                [
                    new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.5.0"), ["net8.0"], IsAllFrameworks: true),
                ]),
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
        /// <c>Directory.Packages.props</c> file they share, and are updated in one batch to different versions of the package.
        /// A single <c>PackageVersion</c> item is added, with the highest of the versions.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_MultipleProjects_PackageVersionMissing_AddsSingleItemWithHighestVersion()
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
            msObject.UpdatePackageVersions(
            [
                (projectAPath, [new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true)]),
                (projectBPath, [new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "2.0.0"), ["net8.0"], IsAllFrameworks: true)]),
            ]);

            // Assert
            XDocument.Load(propsPath).Descendants("PackageVersion")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "1.0.0"), ("Y", "3.0.0"));
            File.ReadAllText(projectAPath).Should().Be(projectContent);
            File.ReadAllText(projectBPath).Should().Be(projectContent);
        }

        /// <summary>
        /// Evaluations are started for two projects, but only the first project is updated. The first project is updated
        /// using its started evaluation, and no project remains loaded afterwards, including the second project, whose
        /// evaluation isn't used.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_EvaluationsStarted_UpdatesProjectAndUnloadsUnusedEvaluations()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFrameworks>net8.0;net9.0</TargetFrameworks>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>";
            var projectAPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectAPath, projectContent);
            var projectBPath = Path.Combine(testDirectory, "projectB.csproj");
            File.WriteAllText(projectBPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);
            msObject.StartEvaluatingForUpdates(projectAPath, ["net8.0", "net9.0"]);
            msObject.StartEvaluatingForUpdates(projectBPath, ["net8.0"]);

            // Act
            msObject.UpdatePackageVersions(
            [
                (projectAPath, [new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0", "net9.0"], IsAllFrameworks: true)]),
            ]);

            // Assert
            File.ReadAllText(projectAPath).Should().Be(projectContent.Replace(@"Version=""1.0.0""", @"Version=""2.0.0"""));
            File.ReadAllText(projectBPath).Should().Be(projectContent);
            ProjectCollection.GlobalProjectCollection.GetLoadedProjects(projectAPath).Should().BeEmpty();
            ProjectCollection.GlobalProjectCollection.GetLoadedProjects(projectBPath).Should().BeEmpty();
        }

        /// <summary>
        /// Two projects are updated in one batch, and the second one has invalid XML. The error of the second project is thrown,
        /// and no file is written, so the first project isn't updated either.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_MultipleProjects_InvalidProject_ThrowsWithoutWritingFiles()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectAContent =
@"<Project Sdk=""Microsoft.NET.Sdk"">
    <PropertyGroup>
        <TargetFramework>net8.0</TargetFramework>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" Version=""1.0.0"" />
    </ItemGroup>
</Project>";
            var projectAPath = Path.Combine(testDirectory, "projectA.csproj");
            File.WriteAllText(projectAPath, projectAContent);
            var projectBPath = Path.Combine(testDirectory, "projectB.csproj");
            File.WriteAllText(projectBPath, "<Project");

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            Action update = () => msObject.UpdatePackageVersions(
            [
                (projectAPath, [new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true)]),
                (projectBPath, [new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true)]),
            ]);

            // Assert
            update.Should().Throw<InvalidOperationException>().WithMessage($"*{projectBPath}*");
            File.ReadAllText(projectAPath).Should().Be(projectAContent);
        }

        /// <summary>
        /// A project file has a UTF-8 byte order mark, an XML declaration, tab indentation, comments, extra spaces in start tags
        /// and single-quoted attributes. Updating a package version attribute and a package version property changes only the
        /// version values, and keeps the rest of the file, including the byte order mark, unchanged.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_VersionValues_PreservesEncodingAndFormatting()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
                "<Project Sdk='Microsoft.NET.Sdk'>\r\n" +
                "\t<PropertyGroup>\r\n" +
                "\t\t<TargetFramework>net8.0</TargetFramework>\r\n" +
                "\t\t<!-- Version of Y -->\r\n" +
                "\t\t<YVersion>1.0.0</YVersion>\r\n" +
                "\t</PropertyGroup>\r\n" +
                "\t<ItemGroup>\r\n" +
                "\t\t<PackageReference   Include='X'   Version='1.0.0' /> <!-- X -->\r\n" +
                "\t\t<PackageReference Include=\"Y\" Version=\"$(YVersion)\"/>\r\n" +
                "\t</ItemGroup>\r\n" +
                "</Project>";
            var projectPath = Path.Combine(testDirectory, "project.csproj");
            File.WriteAllText(projectPath, projectContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageVersions(projectPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            byte[] expected = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(projectContent
                    .Replace("Version='1.0.0'", "Version='2.0.0'")
                    .Replace("<YVersion>1.0.0</YVersion>", "<YVersion>3.0.0</YVersion>")))
                .ToArray();
            File.ReadAllBytes(projectPath).Should().Equal(expected);
        }

        /// <summary>
        /// A project file uses LF line breaks. Adding a package reference to it inserts text with LF line breaks only.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_AddPackageReference_UsesLineBreaksOfFile()
        {
            // Arrange
            using var testDirectory = TestDirectory.Create();

            string projectContent =
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <PropertyGroup>\n" +
                "    <TargetFramework>net8.0</TargetFramework>\n" +
                "  </PropertyGroup>\n" +
                "</Project>\n";
            var projectPath = Path.Combine(testDirectory, "project.csproj");
            File.WriteAllText(projectPath, projectContent);

            var msObject = new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null);

            // Act
            msObject.UpdatePackageVersions(projectPath,
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            File.ReadAllText(projectPath).Should().Be(
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <PropertyGroup>\n" +
                "    <TargetFramework>net8.0</TargetFramework>\n" +
                "  </PropertyGroup>\n" +
                "  <ItemGroup>\n" +
                "    <PackageReference Include=\"X\" Version=\"2.0.0\" />\n" +
                "  </ItemGroup>\n" +
                "</Project>\n");
        }

        /// <summary>
        /// A project references packages X and Z, and is updated with a new version of X and a package Y it doesn't reference.
        /// Y is added between X and Z, as MSBuild orders added items, and the files are the same as when the project is edited
        /// with MSBuild.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_PackageNotReferenced_InsertsItemLikeMSBuild()
        {
            // Arrange
            var files = new Dictionary<string, string>
            {
                ["project.csproj"] =
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <TargetFramework>net8.0</TargetFramework>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageReference Include=\"X\" Version=\"1.0.0\" />\r\n" +
                    "    <PackageReference Include=\"Z\" Version=\"1.0.0\" />\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
            };

            // Act
            Dictionary<string, string> result = UpdatePackageVersionsAndCompareWithXmlEditing(files, "project.csproj",
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            result["project.csproj"].Should().Be(
                "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                "  <PropertyGroup>\r\n" +
                "    <TargetFramework>net8.0</TargetFramework>\r\n" +
                "  </PropertyGroup>\r\n" +
                "  <ItemGroup>\r\n" +
                "    <PackageReference Include=\"X\" Version=\"2.0.0\" />\r\n" +
                "    <PackageReference Include=\"Y\" Version=\"2.0.0\" />\r\n" +
                "    <PackageReference Include=\"Z\" Version=\"1.0.0\" />\r\n" +
                "  </ItemGroup>\r\n" +
                "</Project>\r\n");
        }

        /// <summary>
        /// A multi-targeting project is updated with a package Y for one target framework and a package Z for both target
        /// frameworks, and references neither of them. Each target framework gets a conditional item group with its package
        /// references, and the files are the same as when the project is edited with MSBuild.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_PackageNotReferencedByTargetFrameworks_AddsConditionalItemGroupsLikeMSBuild()
        {
            // Arrange
            var files = new Dictionary<string, string>
            {
                ["project.csproj"] =
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <TargetFrameworks>net8.0;net9.0</TargetFrameworks>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageReference Include=\"X\" Version=\"1.0.0\" />\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
            };

            // Act
            Dictionary<string, string> result = UpdatePackageVersionsAndCompareWithXmlEditing(files, "project.csproj",
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "2.0.0"), ["net9.0"], IsAllFrameworks: false),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Z", "3.0.0"), ["net8.0", "net9.0"], IsAllFrameworks: false),
            ]);

            // Assert
            XDocument.Parse(result["project.csproj"]).Root.Elements("ItemGroup")
                .Select(group => (
                    group.Attribute("Condition")?.Value,
                    string.Join(",", group.Elements("PackageReference").Select(e => $"{e.Attribute("Include").Value}/{e.Attribute("Version").Value}"))))
                .Should().BeEquivalentTo(new (string, string)[]
                {
                    (null, "X/1.0.0"),
                    ("'$(TargetFramework)' == 'net8.0'", "Z/3.0.0"),
                    ("'$(TargetFramework)' == 'net9.0'", "Y/2.0.0,Z/3.0.0"),
                });
        }

        /// <summary>
        /// A project references packages without a version, in a self-closing element and in an element with an end tag. Updating
        /// the packages adds <c>Version</c> metadata elements to the package references, and the files are the same as when the
        /// project is edited with MSBuild.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_PackageReferenceWithoutVersion_AddsVersionMetadataLikeMSBuild()
        {
            // Arrange
            var files = new Dictionary<string, string>
            {
                ["project.csproj"] =
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <TargetFramework>net8.0</TargetFramework>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageReference Include=\"X\" />\r\n" +
                    "    <PackageReference Include=\"Y\"></PackageReference>\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
            };

            // Act
            Dictionary<string, string> result = UpdatePackageVersionsAndCompareWithXmlEditing(files, "project.csproj",
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            XDocument.Parse(result["project.csproj"]).Descendants("PackageReference")
                .Select(e => (e.Attribute("Include").Value, e.Element("Version")?.Value))
                .Should().Equal(("X", "2.0.0"), ("Y", "3.0.0"));
        }

        /// <summary>
        /// A project with CPM references a package X that has a <c>PackageVersion</c> item and a package Y that doesn't. Updating
        /// both packages updates the version of X and adds a <c>PackageVersion</c> item for Y after X in the
        /// <c>Directory.Packages.props</c> file, and the files are the same as when the project is edited with MSBuild.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_CentralPackageManagement_AddsPackageVersionLikeMSBuild()
        {
            // Arrange
            var files = new Dictionary<string, string>
            {
                ["Directory.Packages.props"] =
                    "<Project>\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageVersion Include=\"X\" Version=\"1.0.0\" />\r\n" +
                    "    <PackageVersion Include=\"Z\" Version=\"1.0.0\" />\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
                ["project.csproj"] =
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <TargetFramework>net8.0</TargetFramework>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageReference Include=\"X\" />\r\n" +
                    "    <PackageReference Include=\"Y\" />\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
            };

            // Act
            Dictionary<string, string> result = UpdatePackageVersionsAndCompareWithXmlEditing(files, "project.csproj",
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
                new PackageReferenceVersionUpdate(CreateLibraryDependency("Y", "3.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            result["Directory.Packages.props"].Should().Be(
                "<Project>\r\n" +
                "  <PropertyGroup>\r\n" +
                "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
                "  </PropertyGroup>\r\n" +
                "  <ItemGroup>\r\n" +
                "    <PackageVersion Include=\"X\" Version=\"2.0.0\" />\r\n" +
                "    <PackageVersion Include=\"Y\" Version=\"3.0.0\" />\r\n" +
                "    <PackageVersion Include=\"Z\" Version=\"1.0.0\" />\r\n" +
                "  </ItemGroup>\r\n" +
                "</Project>\r\n");
            result["project.csproj"].Should().Be(files["project.csproj"]);
        }

        /// <summary>
        /// A project references a package with a version that contains a character reference, which text edits don't replace.
        /// The project is edited with MSBuild instead, and the version is updated.
        /// </summary>
        [PlatformFact(Platform.Windows)]
        public void UpdatePackageVersions_VersionWithCharacterReference_UpdatesVersion()
        {
            // Arrange
            var files = new Dictionary<string, string>
            {
                ["project.csproj"] =
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n" +
                    "  <PropertyGroup>\r\n" +
                    "    <TargetFramework>net8.0</TargetFramework>\r\n" +
                    "  </PropertyGroup>\r\n" +
                    "  <ItemGroup>\r\n" +
                    "    <PackageReference Include=\"X\" Version=\"1&#46;0.0\" />\r\n" +
                    "  </ItemGroup>\r\n" +
                    "</Project>\r\n",
            };

            // Act
            Dictionary<string, string> result = UpdatePackageVersionsAndCompareWithXmlEditing(files, "project.csproj",
            [
                new PackageReferenceVersionUpdate(CreateLibraryDependency("X", "2.0.0"), ["net8.0"], IsAllFrameworks: true),
            ]);

            // Assert
            XDocument.Parse(result["project.csproj"]).Descendants("PackageReference")
                .Select(e => (e.Attribute("Include").Value, e.Attribute("Version").Value))
                .Should().Equal(("X", "2.0.0"));
        }

        /// <summary>
        /// Writes <paramref name="files"/> to two directories, updates the project in one of them with
        /// <see cref="MSBuildAPIUtility.UpdatePackageVersions(string, IReadOnlyList{PackageVersionUpdate})"/>, and in the other
        /// one by editing the files with MSBuild, verifies that the files have the same content, and returns that content.
        /// </summary>
        private static Dictionary<string, string> UpdatePackageVersionsAndCompareWithXmlEditing(
            Dictionary<string, string> files,
            string projectFileName,
            IReadOnlyList<PackageVersionUpdate> updates)
        {
            using var testDirectory = TestDirectory.Create();
            string textEditDirectory = Directory.CreateDirectory(Path.Combine(testDirectory, "text")).FullName;
            string xmlEditDirectory = Directory.CreateDirectory(Path.Combine(testDirectory, "xml")).FullName;

            foreach ((string fileName, string content) in files)
            {
                File.WriteAllText(Path.Combine(textEditDirectory, fileName), content);
                File.WriteAllText(Path.Combine(xmlEditDirectory, fileName), content);
            }

            new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null)
                .UpdatePackageVersions(Path.Combine(textEditDirectory, projectFileName), updates);
            new MSBuildAPIUtility(logger: new TestLogger(), virtualProjectBuilder: null)
                .UpdatePackageVersionsUsingXml(Path.Combine(xmlEditDirectory, projectFileName), updates);

            var result = new Dictionary<string, string>();
            foreach (string fileName in files.Keys)
            {
                string content = File.ReadAllText(Path.Combine(textEditDirectory, fileName));
                content.Should().Be(File.ReadAllText(Path.Combine(xmlEditDirectory, fileName)), fileName);
                result[fileName] = content;
            }

            return result;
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
        [InlineData(true)]
        [InlineData(false)]
        public void GetProjectsFromSolution_ExcludesNonRestorableProjects(bool useSlnx)
        {
            // Arrange
            using SimpleTestPathContext pathContext = new();
            string solutionPath = CreateSolutionWithNonRestorableProjects(pathContext.SolutionRoot, useSlnx);
            string expectedProjectPath = Path.Combine(pathContext.SolutionRoot, "a", "a.csproj");

            // Act
            IEnumerable<string> projectList = MSBuildAPIUtility.GetProjectsFromSolution(solutionPath);

            // Assert
            projectList.Should().BeEquivalentTo([expectedProjectPath]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void GetProjectsFromSolution_WithSolutionFilter_ExcludesNonRestorableProjects(bool useSlnx)
        {
            // Arrange
            using SimpleTestPathContext pathContext = new();
            string solutionPath = CreateSolutionWithNonRestorableProjects(pathContext.SolutionRoot, useSlnx);
            string expectedProjectPath = Path.Combine(pathContext.SolutionRoot, "a", "a.csproj");

            string slnfContents = $$"""
                {
                    "solution": {
                        "path": "{{Path.GetFileName(solutionPath)}}",
                        "projects": [
                            "a\\a.csproj",
                            "shared\\shared.shproj",
                            "sharedUpper\\sharedUpper.SHPROJ",
                            "cppShared\\cppShared.vcxitems",
                            "setup\\setup.vdproj",
                            "meta\\meta.metaproj"
                        ]
                    }
                }
                """;
            string slnfPath = Path.Combine(pathContext.SolutionRoot, "filter.slnf");
            File.WriteAllText(slnfPath, slnfContents);

            // Act
            IEnumerable<string> projectList = MSBuildAPIUtility.GetProjectsFromSolution(slnfPath);

            // Assert
            projectList.Should().BeEquivalentTo([expectedProjectPath]);
        }

        private static string CreateSolutionWithNonRestorableProjects(string solutionRoot, bool useSlnx)
        {
            string solutionPath = Path.Combine(solutionRoot, useSlnx ? "solution.slnx" : "solution.sln");
            string solutionContents = useSlnx
                ? """
                  <Solution>
                    <Project Path="a/a.csproj" />
                    <Project Path="shared/shared.shproj" Type="d954291e-2a0b-460d-934e-dc6b0785db48" />
                    <Project Path="sharedUpper/sharedUpper.SHPROJ" Type="d954291e-2a0b-460d-934e-dc6b0785db48" />
                    <Project Path="cppShared/cppShared.vcxitems" Type="8bc9ceb8-8b4a-11d0-8d11-00a0c91bc942" />
                    <Project Path="setup/setup.vdproj" Type="54435603-dbb4-11d2-8724-00a0c9a8b90c" />
                    <Project Path="meta/meta.metaproj" Type="fae04ec0-301f-11d3-bf4b-00c04f79efbc" />
                    <Folder Name="/Solution Items/" />
                  </Solution>
                  """
                : """
                  Microsoft Visual Studio Solution File, Format Version 12.00
                  # Visual Studio Version 17
                  Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "a", "a\a.csproj", "{11111111-1111-1111-1111-111111111111}"
                  EndProject
                  Project("{D954291E-2A0B-460D-934E-DC6B0785DB48}") = "shared", "shared\shared.shproj", "{22222222-2222-2222-2222-222222222222}"
                  EndProject
                  Project("{D954291E-2A0B-460D-934E-DC6B0785DB48}") = "sharedUpper", "sharedUpper\sharedUpper.SHPROJ", "{33333333-3333-3333-3333-333333333333}"
                  EndProject
                  Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "cppShared", "cppShared\cppShared.vcxitems", "{44444444-4444-4444-4444-444444444444}"
                  EndProject
                  Project("{54435603-DBB4-11D2-8724-00A0C9A8B90C}") = "setup", "setup\setup.vdproj", "{55555555-5555-5555-5555-555555555555}"
                  EndProject
                  Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "meta", "meta\meta.metaproj", "{66666666-6666-6666-6666-666666666666}"
                  EndProject
                  Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "Solution Items", "Solution Items", "{77777777-7777-7777-7777-777777777777}"
                  EndProject
                  Global
                  EndGlobal
                  """;

            File.WriteAllText(solutionPath, solutionContents);
            return solutionPath;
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
