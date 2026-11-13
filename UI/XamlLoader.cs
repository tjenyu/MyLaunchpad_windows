using System;
using System.Reflection;
using System.Windows;
using System.Windows.Markup;

namespace MyLaunchpad.UI
{
    /// <summary>
    /// Loads a window's content from an embedded XAML file at run time and fills the window's
    /// fields whose names match x:Name values in the XAML.
    /// </summary>
    internal static class XamlLoader
    {
        public static void Load(Window window, string resourceName)
        {
            using var stream = typeof(XamlLoader).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException("找不到介面資源 " + resourceName);
            var root = (FrameworkElement)XamlReader.Load(stream);
            window.Content = root;
            foreach (var f in window.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (!typeof(DependencyObject).IsAssignableFrom(f.FieldType)) continue;
                var found = root.FindName(f.Name);
                if (found != null && f.FieldType.IsInstanceOfType(found)) f.SetValue(window, found);
            }
        }
    }
}
