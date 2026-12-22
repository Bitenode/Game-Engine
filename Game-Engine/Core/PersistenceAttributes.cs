using System;

namespace Game_Engine.Core
{
    /// <summary>Mark a property/field to be persisted even if it would normally be skipped.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class PersistAttribute : Attribute { }

    /// <summary>Mark a property/field to NOT be persisted by the generic serializer.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class DoNotPersistAttribute : Attribute { }

    /// <summary>
    /// A [Persist] property was renamed: values saved under <see cref="OldName"/> are loaded into it.
    /// The next save writes the new name. When a file holds both names, the current name wins.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = true)]
    public sealed class FormerlySerializedAsAttribute : Attribute
    {
        public string OldName { get; }
        public FormerlySerializedAsAttribute(string oldName) => OldName = oldName ?? "";
    }

    /// <summary>
    /// A component class was renamed or moved to another namespace. Scenes and prefabs that still name
    /// <see cref="OldFullName"/> (e.g. <c>"MyGame.Enemy"</c>) bind to the decorated type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class MovedFromAttribute : Attribute
    {
        public string OldFullName { get; }
        public MovedFromAttribute(string oldFullName) => OldFullName = oldFullName ?? "";
    }
}
