# DESIGN.md - RecBox

RecBox is a Windows desktop recorder (WPF, WPF-UI Fluent controls). One window: the main page on the left, the live
text panel on the right when open, settings as a second page. This file overrides the base guide
(E:/Projects/memory-bank/design/BASE-DESIGN-GUIDE.md) by rule ID; the sleek pass (SL-1 to SL-11) and the motion
guide apply as written unless a row below says otherwise.

## Page structure (1.3.6)

1. Page actions, top right, same place on every page: Live text (opens the panel), Settings.
2. Hero: the record button (112 px) with, beside it, the state word (Ready, Recording, Saved), the timer and one hint
   line. The one focal element of the page (SL-1, C-5).
   Below it, only when there is something to say: errors, notices, and while recording the "live text runs on the
   processor" panel (caution icon, one sentence, one accent button that fixes it).
3. Section "Sound": Microphone, System audio, Spoken language. Each row: icon, title, its detail, the control on the
   right (switch or Change button). The spoken language list (search and boxes) is folded behind Change and opens in
   place; the chips and what Auto picked stay in view. In that row the title shares its line with Change / Done; the
   chips, the search box and the list below use the whole row width.
4. Section "Text and coach": Transcript after Stop, Live text while recording, Live coach (its meeting setup opens in
   place), Translate to.
5. The last recording and Recent.

## Tokens

Colour roles come from the WPF-UI theme (light and dark follow Windows); no raw hex in views except the record colour.

| Role | Token |
|---|---|
| Canvas | Mica backdrop, `ApplicationBackgroundBrush` in screenshots |
| Surface (section panels) | `CardBackgroundFillColorDefaultBrush`, border `CardStrokeColorDefaultBrush` (1 px) |
| Inset surface (coach setup, chips, the language switch's track) | `ControlFillColorSecondaryBrush` |
| Text primary / secondary | `TextFillColorPrimaryBrush` / `TextFillColorSecondaryBrush` |
| Selection, switches on, links, level meters | system accent (`SystemAccentColorPrimaryBrush`, `AccentTextFillColorPrimaryBrush`) |
| Record (button, recording dot) | `RecColor` #D93A2F, hover #C2322A (white glyph on it 4.6:1) |
| Caution text | `SystemFillColorCautionBrush` |
| Picked option of a two-way switch (title bar English / Tiếng Việt, live panel Live text / Coach tabs) | WPF-UI `Primary` appearance: filled with the system accent, its text in `TextOnAccentFillColorPrimaryBrush`; the unpicked one is `Transparent` (no fill, primary text). The language switch sits on an inset track (`ControlFillColorSecondaryBrush`, 2 px padding, radius 6); the live panel tabs sit on the panel surface with no track. No bar under the text. |

Type (Segoe UI Variable, two weights 400 and 600):

| Role | Size |
|---|---|
| Timer | 40, SemiBold, tabular figures |
| Settings title | 20 |
| Body, row titles, section headers | 14 |
| Caption | 12 |

Spacing scale: 4, 8, 12, 16, 20, 24 px. Page margin 24; between sections 20; inside a row 12 to 16.

Radius: panels 8 px, in-page controls and inset surfaces 4 px, chips are pills (height / 2), window corners by Windows.

## Motion (rule IDs refer to MOTION-GUIDE.md)
motion.personality: calm (K-28)

| Token | Value | Motion rule |
|---|---|---|
| Reveal (language list, coach setup opening in place) | opacity 0 to 1, 167 ms, cubic ease-out | K-1, K-3, SL-10 |
| Recording pulse (ring around the record button) | 1.6 s, exponential ease-out, repeats while recording | K-15 |
| Control hover, press, focus | WPF-UI control templates | K-16 |

## Overrides (by base rule ID)

| ID | Override | Why |
|---|---|---|
| Y-3 | Body text is 14 px (Windows Fluent body), captions 12 px | Desktop tool on Windows: Fluent type ramp, dense settings rows (Y-1) |
| C-20 | Red marks the record button and the recording dot | Record red is the universal recorder signifier; there is no destructive red elsewhere |
| C-3 | Switches in the on state use the accent | Standard Windows control look (D-4); the accent count excludes standard switches |
| M-* (375 px) | Narrow width = the window's minimum width, 400 px (705 px with the live text panel at its 300 px minimum) | A desktop window never goes below MinWidth |
| K-16 | Hover, focus and press motion comes from the WPF-UI control templates; no extra per-control transitions | Native Fluent behaviour |

## Additions (repo-only rules)

| ID | Rule |
|---|---|
| RB-1 | Every per-recording choice is one row: icon, title, its current state in words, the control on the right. |
| RB-2 | Lists and long forms that most recordings do not change (spoken language list, coach setup) fold and open in place; what they are set to stays visible when folded. |
| RB-3 | Every new text is in English and Vietnamese (Strings.cs); no long dashes. |
| RB-5 | A value that may not fit its box (picker values, status pills) ends in an ellipsis and shows the whole value on hover; a header beside a chevron wraps. |
| RB-6 | A control that cannot change right now (devices while recording) shows its value as readable body text, never a faded disabled box. |
| RB-7 | A wait that can run past 10 s shows percent done and time left once known, with Cancel beside it. |
| RB-4 | Screenshots: `RecBox.exe --render-ui <dir>` through tools/run-hidden.ps1 only (never on the owner's desktop). It draws every state at normal and narrow width in light and dark, EN and VI, and logs every clipped one-line text and every element the layout cuts, such as a chip or a search box's hint (`clipped in` and `text check` lines in render.log). |