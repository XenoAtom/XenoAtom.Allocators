// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using BenchmarkDotNet.Running;

namespace XenoAtom.Allocators.Bench;

internal class Program
{
    static void Main(string[] args)
    {
        if (args is ["fragmentation"])
        {
            FragmentationReport.Run();
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
