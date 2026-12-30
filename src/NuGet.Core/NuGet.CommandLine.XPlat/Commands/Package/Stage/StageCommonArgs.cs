// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageCommonArgs
    {
        public string? Source { get; init; }
        public string? ApiKey { get; init; }
        public string? ConfigFile { get; init; }
        public bool Interactive { get; init; }
    }
}
