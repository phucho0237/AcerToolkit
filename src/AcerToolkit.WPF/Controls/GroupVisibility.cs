using System.Windows;
using System.Windows.Controls;

namespace AcerToolkit.WPF.Controls;

/// <summary>Hides a group title whose cards are all hidden (features this laptop's firmware doesn't answer).</summary>
public static class GroupVisibility
{
    public static void Update(params Panel[] panels)
    {
        foreach (var panel in panels)
        {
            var groupStyle = panel.TryFindResource("GroupTitle") as Style;
            TextBlock? title = null;
            var anyVisible = false;
            foreach (UIElement child in panel.Children)
            {
                if (child is TextBlock block && block.Style == groupStyle)
                {
                    Close();
                    title = block;
                    anyVisible = false;
                }
                else if (title is not null && child.Visibility == Visibility.Visible)
                {
                    anyVisible = true;
                }
            }
            Close();

            void Close()
            {
                if (title is not null)
                    title.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }
}
