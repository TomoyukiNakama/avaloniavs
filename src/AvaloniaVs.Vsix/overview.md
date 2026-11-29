# avaloniavs – XAML previewer for Avalonia

An **unofficial** XAML previewer and editing toolkit for [Avalonia UI](https://avaloniaui.net/) in Visual Studio 2022
and 2026. The preview is rendered with your application's own Avalonia (in avaloniavs' own preview host,
connected over a named pipe, no TCP), so what you see is what Avalonia renders.

> Not affiliated with or endorsed by AvaloniaUI OÜ. An early version (0.x): please report problems on
> [GitHub](https://github.com/TomoyukiNakama/avaloniavs/issues).

## Features

- **Live preview** next to the XAML, updated as you type; clicks and scrolling reach the application. Zoom, theme
  variant, device form factors with rotation, host application selection, a detachable preview window.
- **Ctrl+Click** an element in the preview to go to its markup.
- **Design in the preview**: drop controls from the Avalonia Toolbox onto the preview; select an element and drag
  it to move it (Canvas position, order in a StackPanel / WrapPanel / DockPanel, or Margin) or drag its handles to
  resize it.
- **Completion** for elements, properties, attached properties, events, enum values, markup extensions, bindings
  (through `x:DataType`), resources and selectors; namespaces are added automatically; new event handlers are written
  into the code-behind.
- **Quick info** with pictures (Grid cells, Margin/Padding/CornerRadius, path data, images) and **go to definition**.
- **Diagnostics** with quick fixes, and **refactorings**: extract shared properties into a style, move a brush or a
  DataTemplate to the resources, remove redundant values across a document.
- Document outline, breadcrumbs, style indicators, colour swatches, XAML colour schemes, snippets, item templates and
  project templates.

## Getting started

1. Install the .NET SDK 8 or later.
2. Build your Avalonia application once.
3. Open an `.axaml` file: the preview appears next to it.

Options are in **Tools > Options > Avalonia**. Developed and tested with Avalonia 12.2 on Windows.

The extension for Visual Studio Code is
[tomoyukinakama.avaloniavs](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.avaloniavs).

## License

MIT. Parts are ported from [AvaloniaRider](https://github.com/fornever/avaloniarider) (MIT).
