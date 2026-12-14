// Copyright (c) aicd0. All rights reserved.
// Licensed under the MIT License.

using ComicReaderUWP.SDK.Plugins;

using Microsoft.UI.Xaml.Controls;

namespace SamplePlugin;

public class SamplePlugin : IPlugin
{
    string IPlugin.Name => "SamplePlugin";

    IconSource? IPlugin.Icon => new FontIconSource() { Glyph = "\uE74C" };

    void IPlugin.Initialize(IPluginContext context)
    {
        context.Logger.D(nameof(SamplePlugin), "Hello, world!");
    }
}
