#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Animation;
using Animator = Game_Engine.Core.Component.Animator;
using AnimState = Game_Engine.Core.Component.AnimState;
using AnimTransition = Game_Engine.Core.Component.AnimTransition;
using AnimCondition = Game_Engine.Core.Component.AnimCondition;
using AnimConditionMode = Game_Engine.Core.Component.AnimConditionMode;
using AnimatorParameter = Game_Engine.Core.Component.AnimatorParameter;
using AnimatorParameterType = Game_Engine.Core.Component.AnimatorParameterType;
using AnimationClip = Game_Engine.Core.Component.AnimationClip;

namespace Game_Engine.Views.Inspector;

/// <summary>
/// Animator inspector: parameters, layers (weight / blend mode / bone mask), states (clip or blend tree)
/// and transitions with multiple AND-ed conditions. Every edit is undoable.
/// </summary>
sealed class AnimatorInspector : ComponentInspector<Animator>
{
    protected override IEnumerable<Control> BuildBodySuffix(IInspectorHost host, Animator target)
    {
        yield return new AnimatorControllerEditor(target);
    }
}

/// <summary>State machine editor body used by <see cref="AnimatorInspector"/>.</summary>
sealed class AnimatorControllerEditor : StackPanel
{
    readonly Animator _anim;
    int _layer;
    int _seenVersion;
    DispatcherTimer? _liveTimer;
    readonly List<Action> _liveUpdaters = new();

    static readonly Dictionary<string, bool> s_folds = new();
    const string AnyStateLabel = "Any State";
    static readonly IBrush CardBg = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255));
    static readonly IBrush CardBorder = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255));

    public AnimatorControllerEditor(Animator anim)
    {
        _anim = anim;
        Spacing = 4;
        Margin = new Thickness(0, 6, 0, 0);
        AttachedToVisualTree += (_, _) =>
        {
            UndoService.Changed += OnUndoChanged;
            _liveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => UpdateLive());
            _liveTimer.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            UndoService.Changed -= OnUndoChanged;
            _liveTimer?.Stop();
        };
        Rebuild();
    }

    void OnUndoChanged()
    {
        if (_anim.DefinitionVersion != _seenVersion)
            Dispatcher.UIThread.Post(Rebuild);
    }

    void UpdateLive()
    {
        foreach (var u in _liveUpdaters) u();
    }

    // ── Undo plumbing ──

    void Edit(string label, Action mutate, bool rebuild = true)
    {
        var before = _anim.CaptureSnapshot();
        mutate();
        _anim.SyncToDTO();
        var after = _anim.CaptureSnapshot();
        var anim = _anim;
        UndoService.Record(new ActionCmd(label, () => anim.RestoreSnapshot(before), () => anim.RestoreSnapshot(after)), label);
        _seenVersion = _anim.DefinitionVersion;
        SceneService.NotifyChanged();
        if (rebuild) Dispatcher.UIThread.Post(Rebuild);
    }

    // ── Build ──

    void Rebuild()
    {
        _anim.EnsureBuilt();
        _seenVersion = _anim.DefinitionVersion;
        _liveUpdaters.Clear();
        Children.Clear();
        if (_layer >= _anim.LayerCount) _layer = 0;

        Children.Add(new TextBlock { Text = "Animator Controller", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 4, 0, 0) });
        Children.Add(Fold("Parameters", BuildParameters()));
        Children.Add(Fold("Layers", BuildLayers()));

        var layerPicker = new ComboBox
        {
            ItemsSource = _anim.Layers.Select((l, i) => $"{i}: {l.Name}").ToList(),
            SelectedIndex = _layer,
            MinWidth = 140,
            FontSize = 11
        };
        layerPicker.SelectionChanged += (_, _) =>
        {
            if (layerPicker.SelectedIndex >= 0 && layerPicker.SelectedIndex != _layer)
            {
                _layer = layerPicker.SelectedIndex;
                Dispatcher.UIThread.Post(Rebuild);
            }
        };
        var live = Hint("");
        int li = _layer;
        _liveUpdaters.Add(() =>
        {
            if (!SceneService.PlayMode) { live.Text = ""; return; }
            var L = li < _anim.LayerCount ? _anim.Layers[li] : null;
            live.Text = L?.CurrentState == null ? "" :
                $"▶ {L.CurrentState.Name} ({L.NormalizedTime:0.00})" + (L.IsBlending && L.NextState != null ? $" → {L.NextState.Name}" : "");
        });
        Children.Add(Row(Label("Editing layer", 90), layerPicker, live));

        Children.Add(Fold("States", BuildStates()));
        Children.Add(Fold("Transitions", BuildTransitions()));
        UpdateLive();
    }

    Control Fold(string title, Control body)
    {
        bool open = !s_folds.TryGetValue(title, out var o) || o;
        return InspectorFold.Section(title, body, open, v => s_folds[title] = v);
    }

    // ── Parameters ──

    Control BuildParameters()
    {
        var panel = new StackPanel { Spacing = 3 };
        foreach (var p in _anim.Parameters.ToList())
        {
            var param = p;
            var name = TextField(param.Name, 110, v =>
            {
                v = v.Trim();
                if (v.Length == 0 || v == param.Name || _anim.GetParameter(v) != null) return;
                Edit("Rename Animator Parameter", () => RenameParameter(param.Name, v));
            });
            var type = Hint(param.Type.ToString());
            type.Width = 50;

            Control def = param.Type switch
            {
                AnimatorParameterType.Float => FloatField(param.DefaultFloat, v => Edit("Edit Parameter Default", () => param.DefaultFloat = v, false)),
                AnimatorParameterType.Int => FloatField(param.DefaultInt, v => Edit("Edit Parameter Default", () => param.DefaultInt = (int)MathF.Round(v), false)),
                AnimatorParameterType.Bool => Check("", param.DefaultBool, v => Edit("Edit Parameter Default", () => param.DefaultBool = v, false)),
                _ => Hint("(trigger)")
            };

            var live = Hint("");
            live.MinWidth = 50;
            _liveUpdaters.Add(() =>
            {
                if (!SceneService.PlayMode) { live.Text = ""; return; }
                live.Text = param.Type switch
                {
                    AnimatorParameterType.Float => "= " + _anim.GetFloat(param.Name).ToString("0.##", CultureInfo.InvariantCulture),
                    AnimatorParameterType.Int => "= " + _anim.GetInt(param.Name),
                    _ => _anim.GetBool(param.Name) ? "= true" : "= false"
                };
            });

            var row = Row(name, type, def, live);
            if (param.Type == AnimatorParameterType.Trigger)
            {
                var fire = SmallButton("Fire", () => _anim.SetTrigger(param.Name));
                ToolTip.SetTip(fire, "Set the trigger now (Play mode)");
                row.Children.Add(fire);
            }
            row.Children.Add(RemoveButton(() => Edit("Remove Animator Parameter", () => _anim.RemoveParameter(param.Name))));
            panel.Children.Add(row);
        }
        if (_anim.Parameters.Count == 0)
            panel.Children.Add(Hint("No parameters. Conditions and blend trees read parameters by name."));

        var add = Row();
        foreach (var t in new[] { AnimatorParameterType.Float, AnimatorParameterType.Int, AnimatorParameterType.Bool, AnimatorParameterType.Trigger })
        {
            var type = t;
            add.Children.Add(SmallButton("+ " + type, () => Edit("Add Animator Parameter",
                () => _anim.AddParameter(UniqueName("New" + type, n => _anim.GetParameter(n) != null), type))));
        }
        panel.Children.Add(add);
        return panel;
    }

    void RenameParameter(string oldName, string newName)
    {
        var p = _anim.GetParameter(oldName);
        if (p == null) return;
        p.Name = newName;
        foreach (var L in _anim.Layers)
        {
            foreach (var t in L.Transitions)
                foreach (var c in t.Conditions)
                    if (c.Parameter == oldName) c.Parameter = newName;
            foreach (var s in L.States.Values)
            {
                if (s.BlendTree == null) continue;
                if (s.BlendTree.ParameterX == oldName) s.BlendTree.ParameterX = newName;
                if (s.BlendTree.ParameterY == oldName) s.BlendTree.ParameterY = newName;
            }
        }
    }

    // ── Layers ──

    Control BuildLayers()
    {
        var panel = new StackPanel { Spacing = 3 };
        for (int i = 0; i < _anim.LayerCount; i++)
        {
            var L = _anim.Layers[i];
            int index = i;
            var card = Card();
            var name = TextField(L.Name, 110, v =>
            {
                v = v.Trim();
                if (v.Length > 0 && v != L.Name) Edit("Rename Layer", () => L.Name = v);
            });

            if (index == 0)
            {
                card.Children.Add(Row(name, Hint("Base layer (always weight 1, full body)")));
                panel.Children.Add(WrapCard(card));
                continue;
            }

            var weight = FloatField(L.Weight, v => Edit("Edit Layer Weight", () => L.Weight = Math.Clamp(v, 0f, 1f), false));
            ToolTip.SetTip(weight, "0..1 — scripts can change it with SetLayerWeight");
            var mode = Combo(new[] { "Override", "Additive" }, (int)L.BlendMode, 90,
                idx => Edit("Edit Layer Blend Mode", () => L.BlendMode = (AnimationLayerBlendMode)idx, false));
            card.Children.Add(Row(name, Label("Weight", 44), weight, mode,
                RemoveButton(() => Edit("Remove Layer", () => { _anim.RemoveLayer(index); if (_layer >= index) _layer = Math.Max(0, _layer - 1); }))));

            var mask = TextField(string.Join(", ", L.MaskBones), 190, v =>
            {
                var names = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (names.SequenceEqual(L.MaskBones)) return;
                Edit("Edit Layer Mask", () => _anim.SetLayerMask(index, names, L.MaskIncludeDescendants), false);
            });
            mask.PlaceholderText = "all bones (or e.g. Spine, LeftArm)";
            ToolTip.SetTip(mask, "Comma-separated bone names this layer affects. Empty = whole body.");
            var desc = Check("+ children", L.MaskIncludeDescendants,
                v => Edit("Edit Layer Mask", () => _anim.SetLayerMask(index, L.MaskBones.ToList(), v), false));
            card.Children.Add(Row(Label("Mask", 44), mask, desc));
            panel.Children.Add(WrapCard(card));
        }
        panel.Children.Add(Row(SmallButton("+ Layer", () => Edit("Add Layer", () =>
        {
            _layer = _anim.AddLayer($"Layer {_anim.LayerCount}", 1f);
        }))));
        return panel;
    }

    // ── States ──

    Control BuildStates()
    {
        var panel = new StackPanel { Spacing = 4 };
        var L = _anim.Layers[_layer];
        var names = L.States.Keys.ToList();

        string currentDefault = _layer == 0 ? _anim.DefaultStateName : L.DefaultStateName;
        var defCombo = Combo(names.ToArray(), names.IndexOf(currentDefault), 140, idx =>
        {
            if (idx < 0 || idx >= names.Count) return;
            var n = names[idx];
            Edit("Set Default State", () => { if (_layer == 0) _anim.DefaultStateName = n; else L.DefaultStateName = n; }, false);
        });
        panel.Children.Add(Row(Label("Default state", 90), defCombo));

        foreach (var s in L.States.Values.ToList())
            panel.Children.Add(WrapCard(BuildStateCard(L, s)));

        if (L.States.Count == 0)
            panel.Children.Add(Hint("No states on this layer."));

        panel.Children.Add(Row(
            SmallButton("+ State", () => Edit("Add State", () =>
                _anim.AddState(new AnimState { Name = UniqueName("New State", n => L.States.ContainsKey(n)), EditorPosition = new System.Numerics.Vector2(80 + L.States.Count * 160, 200) }, _layer))),
            SmallButton("+ Blend Tree", () => Edit("Add Blend Tree State", () =>
                _anim.AddBlendTreeState(UniqueName("Blend Tree", n => L.States.ContainsKey(n)),
                    new BlendTree { ParameterX = FirstNumericParam() ?? "Speed" }, 1f, _layer)))));
        return panel;
    }

    StackPanel BuildStateCard(AnimationLayer L, AnimState s)
    {
        var card = Card();
        int layer = _layer;
        var name = TextField(s.Name, 120, v =>
        {
            v = v.Trim();
            if (v.Length == 0 || v == s.Name || L.States.ContainsKey(v)) return;
            var old = s.Name;
            Edit("Rename State", () => _anim.RenameState(old, v, layer));
        });
        var speed = FloatField(s.Speed, v => Edit("Edit State Speed", () => s.Speed = v, false));
        var kind = Combo(new[] { "Clip", "Blend Tree" }, s.BlendTree != null ? 1 : 0, 90, idx =>
        {
            bool tree = idx == 1;
            if (tree == (s.BlendTree != null)) return;
            Edit("Change State Motion", () => s.BlendTree = tree ? new BlendTree { ParameterX = FirstNumericParam() ?? "Speed" } : null);
        });
        var play = SmallButton("▶", () => _anim.Play(s.Name, 0f, layer));
        ToolTip.SetTip(play, "Make this the current state (preview / Play mode)");
        card.Children.Add(Row(name, Label("Speed", 38), speed, kind, play,
            RemoveButton(() => Edit("Remove State", () => _anim.RemoveState(s.Name, layer)))));

        if (s.BlendTree == null)
        {
            card.Children.Add(Row(Label("Bone clip", 70), MotionPicker(boneOnly: true, current: ClipKey(s.BoneClip), apply: key =>
                Edit("Set State Bone Clip", () => s.BoneClip = LoadBone(key), false))));
            card.Children.Add(Row(Label("Prop. clip", 70), MotionPicker(propertyOnly: true, current: ClipKey(s.Clip), apply: key =>
                Edit("Set State Clip", () => s.Clip = LoadProperty(key), false))));
        }
        else
        {
            BuildBlendTree(card, s.BlendTree);
        }
        return card;
    }

    void BuildBlendTree(StackPanel card, BlendTree bt)
    {
        var typeNames = new[] { "1D", "2D Simple Directional", "2D Freeform Directional", "2D Freeform Cartesian" };
        var type = Combo(typeNames, (int)bt.Type, 160, idx => Edit("Edit Blend Tree Type", () => bt.Type = (BlendTreeType)idx));
        card.Children.Add(Row(Label("Blend", 70), type));

        var numeric = NumericParamNames();
        var px = ParamCombo(numeric, bt.ParameterX, v => Edit("Edit Blend Parameter", () => bt.ParameterX = v, false));
        var row = Row(Label(bt.Is2D ? "Param X" : "Parameter", 70), px);
        if (bt.Is2D)
            row.Children.Add(ParamCombo(numeric, bt.ParameterY, v => Edit("Edit Blend Parameter", () => bt.ParameterY = v, false)));
        card.Children.Add(row);

        for (int i = 0; i < bt.Children.Count; i++)
        {
            var child = bt.Children[i];
            var motion = MotionPicker(current: child.Clip != null ? ClipKey(child.Clip) : ClipKey(child.PropertyClip), apply: key =>
                Edit("Set Blend Motion", () =>
                {
                    if (key.StartsWith("[Bone] ", StringComparison.Ordinal)) { child.Clip = LoadBone(key); child.PropertyClip = null; }
                    else if (key.StartsWith("[Clip] ", StringComparison.Ordinal)) { child.PropertyClip = LoadProperty(key); child.Clip = null; }
                    else { child.Clip = null; child.PropertyClip = null; }
                }, false));
            motion.Width = 150;
            var r = Row(motion);
            if (bt.Is2D)
            {
                r.Children.Add(Label("x", 10));
                r.Children.Add(FloatField(child.Position.X, v => Edit("Edit Blend Position", () => child.Position = new System.Numerics.Vector2(v, child.Position.Y), false), 48));
                r.Children.Add(Label("y", 10));
                r.Children.Add(FloatField(child.Position.Y, v => Edit("Edit Blend Position", () => child.Position = new System.Numerics.Vector2(child.Position.X, v), false), 48));
            }
            else
            {
                r.Children.Add(Label("at", 16));
                r.Children.Add(FloatField(child.Threshold, v => Edit("Edit Blend Threshold", () => child.Threshold = v, false), 52));
            }
            r.Children.Add(Label("×", 10));
            r.Children.Add(FloatField(child.Speed, v => Edit("Edit Blend Motion Speed", () => child.Speed = v, false), 40));
            r.Children.Add(RemoveButton(() => Edit("Remove Blend Motion", () => bt.Children.Remove(child))));
            card.Children.Add(r);
        }

        card.Children.Add(Row(SmallButton("+ Motion", () => Edit("Add Blend Motion", () =>
        {
            var c = new BlendTreeChild();
            if (bt.Is2D)
            {
                float a = bt.Children.Count * MathF.PI / 2f;
                c.Position = bt.Children.Count == 0 ? System.Numerics.Vector2.Zero : new System.Numerics.Vector2(MathF.Round(MathF.Sin(a), 2), MathF.Round(MathF.Cos(a), 2));
            }
            else
                c.Threshold = bt.Children.Count == 0 ? 0f : bt.Children.Max(x => x.Threshold) + 1f;
            bt.Children.Add(c);
        }))));
    }

    // ── Transitions ──

    Control BuildTransitions()
    {
        var panel = new StackPanel { Spacing = 4 };
        var L = _anim.Layers[_layer];
        var stateNames = L.States.Keys.ToList();
        var fromNames = new List<string> { AnyStateLabel };
        fromNames.AddRange(stateNames);

        foreach (var t in L.Transitions.ToList())
        {
            var tr = t;
            tr.MigrateLegacyCondition();
            var card = Card();
            int fromIdx = tr.IsAnyState ? 0 : fromNames.IndexOf(tr.FromState);
            var from = Combo(fromNames.ToArray(), fromIdx, 110, idx =>
            {
                if (idx < 0) return;
                var v = idx == 0 ? AnimTransition.AnyState : fromNames[idx];
                Edit("Edit Transition", () => tr.FromState = v, false);
            });
            var to = Combo(stateNames.ToArray(), stateNames.IndexOf(tr.ToState), 110, idx =>
            {
                if (idx < 0) return;
                var v = stateNames[idx];
                Edit("Edit Transition", () => tr.ToState = v, false);
            });
            card.Children.Add(Row(from, Label("→", 14), to,
                RemoveButton(() => Edit("Remove Transition", () => _anim.RemoveTransition(tr)))));

            var exitBox = FloatField(tr.ExitTime, v => Edit("Edit Exit Time", () => tr.ExitTime = v, false), 48);
            exitBox.IsEnabled = tr.HasExitTime;
            var exit = Check("Exit time", tr.HasExitTime, v => { exitBox.IsEnabled = v; Edit("Edit Exit Time", () => tr.HasExitTime = v, false); });
            var dur = FloatField(tr.TransitionDuration, v => Edit("Edit Transition Duration", () => tr.TransitionDuration = MathF.Max(0f, v), false), 48);
            ToolTip.SetTip(dur, "Crossfade duration in seconds (0 = cut)");
            card.Children.Add(Row(exit, exitBox, Label("Blend (s)", 54), dur));

            if (tr.Conditions.Count == 0 && !tr.HasExitTime)
                card.Children.Add(Hint("Needs a condition or exit time to fire."));

            foreach (var c in tr.Conditions.ToList())
                card.Children.Add(BuildConditionRow(tr, c));

            card.Children.Add(Row(SmallButton("+ Condition", () => Edit("Add Condition", () =>
            {
                var p = _anim.Parameters.FirstOrDefault();
                tr.Conditions.Add(p == null
                    ? new AnimCondition("", AnimConditionMode.If)
                    : new AnimCondition(p.Name, ModesFor(p.Type)[0]));
            }))));
            panel.Children.Add(WrapCard(card));
        }

        if (L.Transitions.Count == 0)
            panel.Children.Add(Hint("No transitions on this layer."));

        var add = SmallButton("+ Transition", () =>
        {
            if (stateNames.Count == 0) return;
            Edit("Add Transition", () => _anim.AddTransition(new AnimTransition
            {
                FromState = L.CurrentState?.Name ?? stateNames[0],
                ToState = stateNames.Count > 1 ? stateNames[1] : stateNames[0],
                TransitionDuration = 0.2f
            }, _layer));
        });
        add.IsEnabled = stateNames.Count > 0;
        panel.Children.Add(Row(add));
        return panel;
    }

    Control BuildConditionRow(AnimTransition tr, AnimCondition c)
    {
        var paramNames = _anim.Parameters.Select(p => p.Name).ToList();
        if (!string.IsNullOrEmpty(c.Parameter) && !paramNames.Contains(c.Parameter))
            paramNames.Add(c.Parameter);

        var decl = _anim.GetParameter(c.Parameter);
        var modes = decl != null ? ModesFor(decl.Type) : AllModes;
        if (!modes.Contains(c.Mode)) modes = modes.Append(c.Mode).ToArray();

        var param = Combo(paramNames.ToArray(), paramNames.IndexOf(c.Parameter), 100, idx =>
        {
            if (idx < 0 || idx >= paramNames.Count) return;
            var name = paramNames[idx];
            Edit("Edit Condition", () =>
            {
                c.Parameter = name;
                var p = _anim.GetParameter(name);
                if (p != null && !ModesFor(p.Type).Contains(c.Mode)) c.Mode = ModesFor(p.Type)[0];
            });
        });
        var mode = Combo(modes.Select(ModeLabel).ToArray(), Array.IndexOf(modes, c.Mode), 80, idx =>
        {
            if (idx < 0 || idx >= modes.Length) return;
            var m = modes[idx];
            Edit("Edit Condition", () => c.Mode = m);
        });
        var row = Row(Label("if", 14), param, mode);
        if (NeedsThreshold(c.Mode))
            row.Children.Add(FloatField(c.Threshold, v => Edit("Edit Condition", () => c.Threshold = v, false), 52));
        row.Children.Add(RemoveButton(() => Edit("Remove Condition", () => tr.Conditions.Remove(c))));
        return row;
    }

    static readonly AnimConditionMode[] AllModes =
    {
        AnimConditionMode.If, AnimConditionMode.IfNot, AnimConditionMode.Greater, AnimConditionMode.Less,
        AnimConditionMode.Equals, AnimConditionMode.NotEquals, AnimConditionMode.Trigger
    };

    static AnimConditionMode[] ModesFor(AnimatorParameterType t) => t switch
    {
        AnimatorParameterType.Float => new[] { AnimConditionMode.Greater, AnimConditionMode.Less },
        AnimatorParameterType.Int => new[] { AnimConditionMode.Greater, AnimConditionMode.Less, AnimConditionMode.Equals, AnimConditionMode.NotEquals },
        AnimatorParameterType.Bool => new[] { AnimConditionMode.If, AnimConditionMode.IfNot },
        _ => new[] { AnimConditionMode.Trigger },
    };

    static string ModeLabel(AnimConditionMode m) => m switch
    {
        AnimConditionMode.If => "is true",
        AnimConditionMode.IfNot => "is false",
        AnimConditionMode.Greater => ">",
        AnimConditionMode.Less => "<",
        AnimConditionMode.Equals => "==",
        AnimConditionMode.NotEquals => "!=",
        AnimConditionMode.Trigger => "triggered",
        _ => "legacy",
    };

    static bool NeedsThreshold(AnimConditionMode m)
        => m is AnimConditionMode.Greater or AnimConditionMode.Less or AnimConditionMode.Equals
             or AnimConditionMode.NotEquals or AnimConditionMode.Legacy;

    // ── Clip catalog ──

    static (DateTime at, string root, List<string> anim, List<string> bone)? s_catalog;

    static (List<string> anim, List<string> bone) Catalog()
    {
        var root = ProjectService.Current?.RootPath ?? "";
        if (s_catalog is { } c && c.root == root && (DateTime.UtcNow - c.at).TotalSeconds < 5)
            return (c.anim, c.bone);

        var anim = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var bone = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clip in AnimationClipAsset.AllCached())
            if (AnimationClipAsset.GetPath(clip) is { } p) anim.Add(p.Replace('\\', '/'));
        foreach (var clip in BoneAnimationClipAsset.AllCached())
            if (BoneAnimationClipAsset.GetPath(clip) is { } p) bone.Add(p.Replace('\\', '/'));

        if (root.Length > 0 && Directory.Exists(root))
        {
            try
            {
                int n = 0;
                foreach (var f in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    if (++n > 20000) break;
                    var ext = Path.GetExtension(f);
                    bool isAnim = ext.Equals(".anim", StringComparison.OrdinalIgnoreCase);
                    bool isBone = ext.Equals(".boneanim", StringComparison.OrdinalIgnoreCase);
                    if (!isAnim && !isBone) continue;
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (rel.StartsWith("Build", StringComparison.OrdinalIgnoreCase) || rel.Contains("/bin/") || rel.Contains("/obj/")) continue;
                    (isAnim ? anim : bone).Add(rel);
                }
            }
            catch { /* unreadable folders */ }
        }

        var result = (anim.ToList(), bone.ToList());
        s_catalog = (DateTime.UtcNow, root, result.Item1, result.Item2);
        return result;
    }

    static string ClipKey(BoneAnimationClip? clip)
    {
        if (clip == null) return "";
        var p = BoneAnimationClipAsset.GetPath(clip);
        return p != null ? "[Bone] " + p.Replace('\\', '/') : "[Bone] " + clip.Name + " (unsaved)";
    }

    static string ClipKey(AnimationClip? clip)
    {
        if (clip == null) return "";
        var p = AnimationClipAsset.GetPath(clip);
        return p != null ? "[Clip] " + p.Replace('\\', '/') : "[Clip] " + clip.Name + " (unsaved)";
    }

    BoneAnimationClip? LoadBone(string key)
    {
        if (!key.StartsWith("[Bone] ", StringComparison.Ordinal)) return null;
        var clip = BoneAnimationClipAsset.Load(key.Substring(7));
        if (clip != null) _anim.RemapBoneClip(clip);
        return clip;
    }

    static AnimationClip? LoadProperty(string key)
        => key.StartsWith("[Clip] ", StringComparison.Ordinal) ? AnimationClipAsset.Load(key.Substring(7)) : null;

    ComboBox MotionPicker(string current, Action<string> apply, bool boneOnly = false, bool propertyOnly = false)
    {
        var (anim, bone) = Catalog();
        var items = new List<string> { "(none)" };
        if (!propertyOnly) items.AddRange(bone.Select(b => "[Bone] " + b));
        if (!boneOnly) items.AddRange(anim.Select(a => "[Clip] " + a));
        if (!string.IsNullOrEmpty(current) && !items.Contains(current)) items.Add(current);
        int sel = string.IsNullOrEmpty(current) ? 0 : items.IndexOf(current);
        return Combo(items.ToArray(), sel, 220, idx =>
        {
            if (idx < 0 || idx >= items.Count) return;
            var key = items[idx];
            if (key == current || key.EndsWith(" (unsaved)", StringComparison.Ordinal)) return;
            apply(idx == 0 ? "" : key);
        });
    }

    // ── Helpers ──

    List<string> NumericParamNames()
        => _anim.Parameters.Where(p => p.Type is AnimatorParameterType.Float or AnimatorParameterType.Int).Select(p => p.Name).ToList();

    string? FirstNumericParam() => NumericParamNames().FirstOrDefault();

    ComboBox ParamCombo(List<string> names, string current, Action<string> apply)
    {
        var items = new List<string>(names);
        if (!string.IsNullOrEmpty(current) && !items.Contains(current)) items.Add(current);
        return Combo(items.ToArray(), items.IndexOf(current), 100, idx =>
        {
            if (idx >= 0 && idx < items.Count && items[idx] != current) apply(items[idx]);
        });
    }

    static string UniqueName(string baseName, Func<string, bool> taken)
    {
        if (!taken(baseName)) return baseName;
        for (int i = 1; ; i++)
            if (!taken($"{baseName} {i}")) return $"{baseName} {i}";
    }

    static StackPanel Row(params Control[] children)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var c in children) sp.Children.Add(c);
        return sp;
    }

    static StackPanel Card() => new() { Spacing = 3 };

    static Border WrapCard(Control content) => new()
    {
        Child = content,
        Background = CardBg,
        BorderBrush = CardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(5, 4)
    };

    static TextBlock Label(string text, double width) => new()
    {
        Text = text,
        Width = width,
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center
    };

    static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Opacity = 0.7,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };

    static Button SmallButton(string text, Action click)
    {
        var b = new Button { Content = text, FontSize = 11, Padding = new Thickness(6, 1), MinHeight = 22, VerticalAlignment = VerticalAlignment.Center };
        b.Click += (_, _) => click();
        return b;
    }

    static Button RemoveButton(Action click)
    {
        var b = SmallButton("✕", click);
        ToolTip.SetTip(b, "Remove");
        return b;
    }

    static CheckBox Check(string text, bool value, Action<bool> changed)
    {
        var cb = new CheckBox { Content = text, IsChecked = value, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        cb.IsCheckedChanged += (_, _) => changed(cb.IsChecked == true);
        return cb;
    }

    static ComboBox Combo(string[] items, int selected, double width, Action<int> changed)
    {
        var cb = new ComboBox
        {
            ItemsSource = items,
            SelectedIndex = selected,
            Width = width,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        cb.SelectionChanged += (_, _) => changed(cb.SelectedIndex);
        return cb;
    }

    static TextBox TextField(string value, double width, Action<string> commit)
    {
        var tb = new TextBox { Text = value, Width = width, FontSize = 11, MinHeight = 22, Padding = new Thickness(4, 1), VerticalAlignment = VerticalAlignment.Center };
        void Commit() => commit(tb.Text ?? "");
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    static TextBox FloatField(float value, Action<float> commit, double width = 56)
    {
        var last = value;
        var tb = new TextBox
        {
            Text = value.ToString("0.###", CultureInfo.InvariantCulture),
            Width = width,
            FontSize = 11,
            MinHeight = 22,
            Padding = new Thickness(4, 1),
            VerticalAlignment = VerticalAlignment.Center
        };
        void Commit()
        {
            var text = (tb.Text ?? "").Trim().Replace(',', '.');
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || float.IsNaN(v))
            {
                tb.Text = last.ToString("0.###", CultureInfo.InvariantCulture);
                return;
            }
            if (MathF.Abs(v - last) < 1e-7f) return;
            last = v;
            commit(v);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }
}
