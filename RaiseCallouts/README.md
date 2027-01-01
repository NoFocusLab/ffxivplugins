# Raise Callouts

Posts "Raising <name>" in party chat whenever **you** raise someone: Raise, Resurrection,
Ascend, Egeiro, Verraise, Angel Whisper, and the field-content raises (Variant Raise, Lost Arise, Phantom
Chemist's Revive and the like). Not the healer Limit Break 3, which raises everyone. It watches the cast itself, so it works no matter what
pressed the button (RotationSolver Reborn, Wrath, a macro, your hotbar). `/raisecall` for settings,
`/raisecall on|off|test`.

- **Hard casts:** posted 0.3 s into the cast bar (adjustable), so an instant cancel says nothing.
- **Instant raises** (Swiftcast, Dualcast): no cast bar, so posted as the press is accepted.
- **Once per target** until they're up again (a stopped and restarted cast isn't repeated; after 60 s it is);
  nothing if someone else's raise is already on them.
- **Message template:** `{target}`, `{spell}`, `{how}` (" (instant)"). Default `Raising {target}{how}`.
- **Party chat or echo** (only you see it). Only in a party by default; optional duties-only.

Each party callout writes two lines to Dalamud's log (`/xllog`): what triggered it, and how long it took to
show in chat.

## Unverified (needs an in-game check)
- Posting on the press (0.1.1) has not run in game.
