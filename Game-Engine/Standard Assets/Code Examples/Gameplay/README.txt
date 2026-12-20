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
            PauseToggle (P / Escape), GameSaveHotkeys (F5/F9), QuitOnEscape
UI:         HealthBarBinder, ScoreDisplay, InteractPrompt, SimpleInventory
2D:         SpriteMover2D, TilemapDemoFiller

Playable loop
-------------
Open Scenes/2D Playground.scene and press Play.
A/D move, W/Up/Space jump. The player uses Rigidbody2D + BoxCollider2D and stands on the bottom tile row.
P or Escape pauses (Time.paused), F5/F9 save/load Health + inventory + transforms.
Main Menu / Playground async loads show the built-in loading overlay.
HUD buttons take damage, heal, and add a coin. Tab / D-pad move UI focus; Enter / A submit.

Notes
-----
- DamageZone / Checkpoint / LoadSceneOnTrigger overlap TriggerVolume presets — use either.
- Pause sets Time.paused (scaled deltaTime is 0; unscaledDeltaTime still advances).
- Interact action defaults to E (engine Input map). Flashlight falls back to F; Pause to P.
- Prefer trigger Collider.IsTrigger = true on zone / pickup / door objects.
- UIText uses Standard Assets/Fonts/Default.fnt (generated on first use if missing).

Interfaces
----------
IDamageable — engine (Game_Engine.Core.Component)
ISaveable — Game_Engine.Core.SaveSystem (Health, SimpleInventory)
IInteractable, IPickupReceiver — this folder (sample contracts)
