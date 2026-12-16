Standard Assets — Gameplay samples
==================================

Small Behavior scripts under Add Component → Samples/Gameplay.
They compile with the editor (copied into new projects via Standard Assets).

Quick packs
-----------
Survival:   Health, DamageZone, HealZone, DestroyOnDeath, RespawnOnDeath, Checkpoint
Props:      RotateConstant, BobAndWeave, DoorSlider, PlatformMover, FollowTarget, LookAtTarget
FPS bits:   FlashlightToggle, SimpleProjectile, InteractRay, InteractPrompt, SprintModifier
Juice:      LightFlicker, LightPulse, EmissiveBlink, DayNightDrive
Planet:     GravityAlign, SurfaceSnapOnce, AltitudeFogHint, LandmarkBillboard
Flow:       LoadSceneOnTrigger, TimedDestroy, EnableAfterDelay, PlaySoundOnEnable,
            PauseToggle (P), QuitOnEscape
UI:         HealthBarBinder, ScoreDisplay, InteractPrompt, SimpleInventory

Notes
-----
- DamageZone / Checkpoint / LoadSceneOnTrigger overlap TriggerVolume presets — use either.
- Pause is cooperative (GameplayPause.IsPaused); there is no Time.timeScale.
- Interact action defaults to E (engine Input map). Flashlight falls back to F; Pause to P.
- Prefer trigger Collider.IsTrigger = true on zone / pickup / door objects.

Interfaces
----------
IDamageable — engine (Game_Engine.Core.Component)
IInteractable, IPickupReceiver — this folder (sample contracts)
