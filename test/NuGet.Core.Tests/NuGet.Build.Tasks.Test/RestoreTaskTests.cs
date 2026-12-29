// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Build.Framework;
using NuGet.Common;
using NuGet.Test.Utility;
using Xunit;
using TaskItem = Microsoft.Build.Utilities.TaskItem;

namespace NuGet.Build.Tasks.Test
{
    [CollectionDefinition(nameof(RestoreTaskCollection), DisableParallelization = true)]
    public sealed class RestoreTaskCollection
    {
    }

    [Collection(nameof(RestoreTaskCollection))]
    public class RestoreTaskTests
    {
        [Fact]
        public async Task Execute_CallerSynchronizationContextIsNotPumped_CompletesAsync()
        {
            // Arrange
            using var directory = TestDirectory.Create();
            string projectPath = Path.Combine(directory, "project.csproj");
            string outputPath = Path.Combine(directory, "obj");
            string configPath = Path.Combine(directory, "NuGet.Config");
            File.WriteAllText(configPath, "<configuration><packageSources><clear /></packageSources></configuration>");
            var engine = new TestBuildEngine();
            using var task = new RestoreTask
            {
                BuildEngine = engine,
                RestoreGraphItems = new[]
                {
                    CreateItem("RestoreSpec"),
                    CreateItem("ProjectSpec",
                        ("ProjectName", "project"), ("ProjectPath", projectPath),
                        ("ProjectStyle", "PackageReference"), ("OutputPath", outputPath),
                        ("PackagesPath", Path.Combine(directory, "packages")), ("ConfigFilePaths", configPath),
                        ("NuGetAudit", "false")),
                    CreateItem("TargetFrameworkInformation",
                        ("TargetFramework", "net472"), ("TargetFrameworkIdentifier", ".NETFramework"),
                        ("TargetFrameworkVersion", "v4.7.2"), ("TargetFrameworkMoniker", ".NETFramework,Version=v4.7.2"))
                }
            };
            bool succeeded = false;

            try
            {
                // Act
                await NonPumpingSynchronizationContext.RunAsync(() => succeeded = task.Execute());

                // Assert
                Assert.True(succeeded, engine.TestLogger.ShowMessages());
                Assert.True(File.Exists(Path.Combine(outputPath, "project.assets.json")));
            }
            finally
            {
                engine.DisposeRegisteredTaskObjects(RegisteredTaskObjectLifetime.Build);
            }

            ITaskItem CreateItem(string type, params (string Name, string Value)[] metadata)
            {
                var item = new TaskItem(Guid.NewGuid().ToString());
                item.SetMetadata("Type", type);
                item.SetMetadata("ProjectUniqueName", projectPath);
                foreach ((string name, string value) in metadata)
                {
                    item.SetMetadata(name, value);
                }
                return item;
            }
        }

        // StaticState exposes process-global events, and there is no way to clear their subscriptions, so each test
        // subscribes a private marker handler, asserts only on its own local counter, and unsubscribes in a finally.

        [Fact]
        public void Execute_MultipleRestoresInOneBuild_DoesNotEndRestoreStateUntilTheBuildEnds()
        {
            var buildEngine = new TestBuildEngine();
            int ended = 0;
            Action handler = () => ended++;
            StaticState.BuildEnded += handler;

            try
            {
                // A build can restore more than once - the Arcade SDK restores its toolset and then the solution from
                // a single target - and the second restore is entitled to reuse the plugin processes the first one
                // started. Neither restore may end the shared restore state.
                Execute(buildEngine);
                Assert.Equal(0, ended);

                Execute(buildEngine);
                Assert.Equal(0, ended);

                // MSBuild disposes build-lifetime task objects when the build ends, including before it reuses the
                // node for the next build. That is when the state must be torn down, exactly once.
                buildEngine.DisposeRegisteredTaskObjects(RegisteredTaskObjectLifetime.Build);
                Assert.Equal(1, ended);
            }
            finally
            {
                StaticState.BuildEnded -= handler;
            }
        }

        [Fact]
        public void Execute_BuildEngineDoesNotSupportRegisteredTaskObjects_EndsRestoreStateImmediately()
        {
            var buildEngine = new LegacyTestBuildEngine();
            int ended = 0;
            Action handler = () => ended++;
            StaticState.BuildEnded += handler;

            try
            {
                // A host that cannot defer the teardown to the end of the build must still get one, so fall back to
                // ending the restore state here rather than leaking plugin processes into a reused process.
                Execute(buildEngine);

                Assert.Equal(1, ended);
            }
            finally
            {
                StaticState.BuildEnded -= handler;
            }
        }

        private static void Execute(IBuildEngine buildEngine)
        {
            using (var task = new RestoreTask
            {
                BuildEngine = buildEngine,
                RestoreGraphItems = Array.Empty<ITaskItem>(),
                HideWarningsAndErrors = true,
            })
            {
                Assert.True(task.Execute());
            }
        }

        /// <summary>
        /// A build engine that predates <see cref="IBuildEngine4" /> and so cannot hold an object for the lifetime of
        /// the build.
        /// </summary>
        private sealed class LegacyTestBuildEngine : IBuildEngine
        {
            public int ColumnNumberOfTaskNode => 0;

            public bool ContinueOnError => false;

            public int LineNumberOfTaskNode => 0;

            public string ProjectFileOfTaskNode => string.Empty;

            public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => true;

            public void LogCustomEvent(CustomBuildEventArgs e) { }

            public void LogErrorEvent(BuildErrorEventArgs e) { }

            public void LogMessageEvent(BuildMessageEventArgs e) { }

            public void LogWarningEvent(BuildWarningEventArgs e) { }
        }
    }
}
