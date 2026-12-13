using Avalonia.Controls;

namespace KScript.UI
{
    /// <summary>Keep native items alive across redraws, but dispatch to the latest handler scope.</summary>
    internal sealed class WindowMenus
    {
        private readonly UISession session;
        private readonly NativeMenu bar = new();
        private readonly NativeMenu app;
        private int appCount;
        private bool closed;

        public WindowMenus(UISession session, Window window, DockPanel root, NativeMenu applicationMenu)
        {
            this.session = session;
            app = applicationMenu;
            NativeMenu.SetMenu(window, bar);
            var fallback = new NativeMenuBar();
            DockPanel.SetDock(fallback, Dock.Top);
            root.Children.Insert(0, fallback);
            window.Closed += (_, _) =>
            {
                closed = true;
                Trim(app, appCount, 0);
            };
        }

        public void Update(UINode window)
        {
            // A close_window handler still triggers one last redraw.
            if (closed) return;
            int menus = 0, commands = 0;
            foreach (var node in window.Children.Where(n => n.Type == "Menu"))
            {
                if (app != null && node.Flag("application"))
                {
                    // Only the prefix belongs to us. Preserve the system's Hide, Quit, etc.
                    foreach (var child in node.Children) Patch(app, commands++, appCount, child);
                    continue;
                }
                if (menus == bar.Items.Count) bar.Items.Add(new NativeMenuItem { Menu = new NativeMenu() });
                var menu = (NativeMenuItem)bar.Items[menus++];
                menu.Header = node.String("title");
                int old = menu.Menu.Items.Count;
                for (int i = 0; i < node.Children.Count; i++) Patch(menu.Menu, i, old, node.Children[i]);
                Trim(menu.Menu, old, node.Children.Count);
            }
            Trim(bar, bar.Items.Count, menus);
            Trim(app, appCount, commands);
            appCount = commands;
        }

        private static void Trim(NativeMenu menu, int count, int keep)
        {
            while (count > keep) menu.Items.RemoveAt(--count);
        }

        private void Patch(NativeMenu menu, int index, int old, UINode node)
        {
            bool separator = node.Type == "MenuSeparator";
            if (index >= old || (menu.Items[index] is NativeMenuItemSeparator) != separator)
            {
                if (index < old) menu.Items.RemoveAt(index);
                if (separator) menu.Items.Insert(index, new NativeMenuItemSeparator());
                else
                {
                    var item = new NativeMenuItem();
                    item.Click += (_, _) => session.Fire((UINode)item.CommandParameter, "on_click");
                    menu.Items.Insert(index, item);
                }
            }
            if (menu.Items[index] is NativeMenuItem command)
            {
                command.Header = node.Text;
                command.CommandParameter = node;
                command.IsEnabled = !node.Flag("disabled") && node.Handlers.ContainsKey("on_click");
            }
        }
    }
}
