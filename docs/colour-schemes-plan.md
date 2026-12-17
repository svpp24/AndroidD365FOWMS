# Colour schemes: app and portal (18 Dec 2026)

**Status: built 18 Dec 2026, all nine.** Portal: header > Colours (scheme.js, styles.css). App: Settings > Colours, signed in or out (Theme.kt ColourScheme, ThemePreferences "colour_scheme"); the Home header, line and warehouse chip follow it. Harbour stays the default; an app without this version keeps Harbour.

The user's request: "a,l,m1,m5,w1,w2 make all these available colour schemes for the app and portal."
Mock with every value: `docs/mocks/colour-palette.html` (options A, L, M1, M5, W1, W2).

## Schemes

| Id | Name | Header | Header line | Main button (text) | Links / second button | Chip (text) | Scan line / scan bg | Page, card, line, text, muted |
|---|---|---|---|---|---|---|---|---|
| A | Harbour (default) | #00203E | #00A5A4 | #EA6A12 (white) | #1E3A8A | #FF6800 (white) | #00A5A4 / #E8F7F7 | unchanged |
| L | Amber | #1F2A37 | #F1B434 | #F1B434 (#161616) | #1F4E79 | #F1B434 (#161616) | #C98A00 / #FEF7E6 | unchanged |
| M1 | Ember | #0B1B33 | #FF7A1A | #FF7A1A (#161616) | #1D4ED8 | #FF7A1A (#161616) | #FF7A1A / #FFF4EB | #F8FAFC #FFFFFF #E2E8F0 #0F172A #475569 |
| M5 | Citrus | #14181B | #B7F34D | #B7F34D (#161616) | #14181B | #B7F34D (#161616) | #7CB518 / #F4FCE3 | #F9FAF7 #FFFFFF #E4E7DF #14181B #4B5458 |
| M1T | Ember teal | #0B1B33 | #14B8A6 | #FF7A1A (#161616) | #0F5E73 | #FF7A1A (#161616) | #14B8A6 / #E6F7F5 | as M1 |
| LN | Amber navy | #00203E | #FFC233 | #FFC233 (#161616) | #1E3A8A | #FFC233 (#161616) | #C98A00 / #FFF8E6 | unchanged |
| M5N | Citrus navy | #00203E | #B7F34D | #B7F34D (#161616) | #1E3A8A | #B7F34D (#161616) | #7CB518 / #F4FCE3 | unchanged |
| W1 | Ocean | #00203E | #0B5CAD | #0B5CAD (white) | #0B5CAD | #0B5CAD (white) | #0B5CAD / #E6F0FA | #F4F5F7 #FFFFFF #D9DEE4 #16202B #4F5B67 |
| W2 | Sky | #0F548C | #479EF5 | #0F6CBD (white) | #115EA3 | #0F548C (white) | #0F6CBD / #EBF3FC | #FAFAFA #FFFFFF #E0E0E0 #242424 #616161 |

Hover/pressed button: A #C85A0E, M1T #E8640A, LN #E6AC1F, M5N #9FDD33, L #D99A16, M1 #E8640A, M5 #9FDD33, W1 #08488A, W2 #115EA3.
On-hand panel = header colour. Status colours (good, problem, needs attention, recount, counting, neutral) stay the same in every scheme.
All six pass contrast 4.5 for text except A (white on orange 3.1, chip 2.9), kept as the default because it is today's look.

## Suggested behaviour (defaults, to confirm with the user)
- Default is A, so nothing changes for anyone who doesn't choose.
- Each person picks their own: handheld Settings > Colours; portal user menu > Colours. Saved on the device / in the browser.
- Logo, Home wallpaper, layout, sizes and text stay the same. Only colours change.
- No forced update: older app versions just keep A.
- Keep the text-colour rule: black text on L, M1, M5 buttons and chips; white on A, W1, W2.

## Names shown to users (user, 18 Dec 2026: name them differently)
Harbour (A, default), Amber (L), Ember (M1), Citrus (M5), Ocean (W1), Sky (W2). Picker mock: docs/mocks/colour-scheme-picker.html.

## Added 18 Dec 2026 (user: "add ember teal, amber navy and citrus navy")
Nine schemes in this order: Harbour (default), Amber, Amber navy, Ember, Ember teal, Citrus, Citrus navy, Ocean, Sky. Black text on all the new ones. Variations mock: docs/mocks/colour-scheme-variations.html.
