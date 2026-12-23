using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Syno.TableView;

/// <summary>
/// The keys pressed while a pointer gesture runs: the marquee, a row drag or a header gesture.
/// </summary>
/// <remarks>
/// Capturing the pointer moves no focus, so a key goes to whatever had focus before, inside the
/// table or not. The preview at the root of the window's content hears it wherever that is, and
/// before a dialog around the table that would close on Escape.
/// </remarks>
internal sealed class GestureKeys
{
    private readonly UIElement? _root;
    private readonly Action<VirtualKey> _pressed;

    /// <param name="element">An element of the window the gesture runs in.</param>
    /// <param name="pressed">Told each key. Escape is the gesture's, so nothing else receives it.</param>
    internal GestureKeys(UIElement element, Action<VirtualKey> pressed)
    {
        _root = element.XamlRoot?.Content;
        _pressed = pressed;
        if (_root is not null)
        {
            _root.PreviewKeyDown += OnKey;
        }
    }

    internal void Stop()
    {
        if (_root is not null)
        {
            _root.PreviewKeyDown -= OnKey;
        }
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
        }

        _pressed(e.Key);
    }
}
