#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Lerps between closed/open local positions on trigger enter or Interact / action.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(Collider))]
public sealed class DoorSlider : Behavior, IInteractable
{
    [Persist] public float ClosedX { get; set; }
    [Persist] public float ClosedY { get; set; }
    [Persist] public float ClosedZ { get; set; }
    [Persist] public float OpenX { get; set; }
    [Persist] public float OpenY { get; set; } = 2.5f;
    [Persist] public float OpenZ { get; set; }
    [Persist] public float DurationSeconds { get; set; } = 0.6f;
    [Persist] public bool OpenOnTriggerEnter { get; set; } = true;
    [Persist] public bool ToggleOnInteract { get; set; } = true;
    [Persist] public string TagFilter { get; set; } = "Player";
    [Persist] public string InteractAction { get; set; } = "Interact";

    float _t;
    bool _isOpen;
    bool _captured;
    SN.Vector3 _closedPos;
    SN.Vector3 _openPos;

    public override void Start()
    {
        _closedPos = new SN.Vector3(ClosedX, ClosedY, ClosedZ);
        _openPos = new SN.Vector3(OpenX, OpenY, OpenZ);
        // If closed equals zero defaults and we never authored Closed*, capture current local pos.
        if (_closedPos.LengthSquared() < 1e-8f && _openPos.LengthSquared() > 1e-8f)
            _closedPos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
        _captured = true;
        ApplyPose(0f);
    }

    public override void OnTriggerEnter(Collider? other)
    {
        if (!OpenOnTriggerEnter || other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;
        SetOpen(true);
    }

    public void Interact(GameObject? actor)
    {
        if (!ToggleOnInteract) return;
        SetOpen(!_isOpen);
    }

    public void SetOpen(bool open)
    {
        _isOpen = open;
    }

    public override void Update()
    {
        if (!_captured) return;

        float speed = DurationSeconds <= 1e-4f ? 1f : Time.deltaTime / DurationSeconds;
        if (GameplayPause.IsPaused) speed = 0f;
        _t = Math.Clamp(_t + (_isOpen ? speed : -speed), 0f, 1f);
        ApplyPose(Smooth01(_t));
    }

    void ApplyPose(float u)
    {
        var p = SN.Vector3.Lerp(_closedPos, _openPos, u);
        Transform.Position = new Vector3(p.X, p.Y, p.Z);
    }

    static float Smooth01(float t) => t * t * (3f - 2f * t);
}
