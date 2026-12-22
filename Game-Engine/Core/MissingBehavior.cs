#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Game_Engine.Core
{
    /// <summary>
    /// Stands in for a saved component whose type cannot be resolved (script deleted, renamed, failed to
    /// compile, or the project is open in Restricted Mode). It keeps the original type name and the raw
    /// serialized data, so saving the scene or prefab writes them back unchanged.
    /// <see cref="SceneSerialization.RebindMissingBehaviors"/> swaps in the real component once the type exists again.
    /// </summary>
    public sealed class MissingBehavior : Behavior
    {
        readonly BehaviorDTO _original;

        public MissingBehavior() : this(new BehaviorDTO(), "") { }

        internal MissingBehavior(BehaviorDTO original, string reason)
        {
            _original = new BehaviorDTO
            {
                Type = original.Type,
                Properties = original.Properties != null
                    ? new Dictionary<string, object?>(original.Properties, StringComparer.Ordinal)
                    : null
            };
            Reason = reason ?? "";
        }

        /// <summary>The type name exactly as written in the file (usually assembly-qualified).</summary>
        public string MissingTypeName => _original.Type ?? "";

        /// <summary>Full type name without the assembly part, for display.</summary>
        public string MissingTypeDisplayName
        {
            get
            {
                var n = MissingTypeName;
                var comma = n.IndexOf(',');
                return comma > 0 ? n[..comma].Trim() : n;
            }
        }

        /// <summary>Why the component could not be created (type not found, constructor threw, ...).</summary>
        public string Reason { get; }

        /// <summary>Names of the saved properties that are being preserved.</summary>
        public IReadOnlyList<string> PreservedPropertyNames
            => _original.Properties?.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() ?? new List<string>();

        /// <summary>Copy of the data to write back on save.</summary>
        internal BehaviorDTO ToOriginalDto() => new()
        {
            Type = _original.Type,
            Properties = _original.Properties != null
                ? new Dictionary<string, object?>(_original.Properties, StringComparer.Ordinal)
                : null
        };

        internal BehaviorDTO OriginalDto => _original;

#if !PLAYER
        /// <summary>Read-only Inspector body (picked up by the Inspector's BuildInspector convention).</summary>
        public object BuildInspector()
        {
            var panel = new Avalonia.Controls.StackPanel { Spacing = 4 };
            panel.Children.Add(new Avalonia.Controls.TextBlock
            {
                Text = $"Missing script: {MissingTypeDisplayName}",
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0xE5, 0xA5, 0x3B)),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            panel.Children.Add(new Avalonia.Controls.TextBlock
            {
                Text = (string.IsNullOrWhiteSpace(Reason) ? "" : Reason + "\n")
                       + "The saved data is kept and written back unchanged. The component comes back "
                       + "automatically when the script compiles again.",
                Opacity = 0.8,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            var names = PreservedPropertyNames;
            if (names.Count > 0)
            {
                panel.Children.Add(new Avalonia.Controls.TextBlock
                {
                    Text = "Preserved fields: " + string.Join(", ", names),
                    Opacity = 0.65,
                    FontSize = 11,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                });
            }
            return panel;
        }
#endif
    }
}
