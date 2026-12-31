# Colours

Tokama has two themes, Light and Night. They use the same names, and every colour on a screen comes from one of them. A stylesheet outside `src/Tokama/Styles/Shared/Tokens/` never holds a colour of its own; a test fails when one does.

Pick a colour by what it is for, not by how it looks: an error is `--color-danger` in both themes, even though the two reds differ.

![The colours of the Light theme](colours-light.svg)

![The colours of the Night theme](colours-dark.svg)

## The values as text

| Name | Light | Night | Used for |
|---|---|---|---|
| `--color-bg` | `#F6F8FC` | `#0E131D` | The page itself, and the phone tab bar |
| `--color-veil` | `rgba(246, 248, 252, 0.3)` | `rgba(14, 19, 29, 0.3)` | Over the grain of the paper, so that it stays soft |
| `--color-side` | `rgba(31, 91, 255, 0.04)` | `rgba(140, 175, 255, 0.03)` | The side bar, over the paper |
| `--color-card` | `rgba(255, 255, 255, 0.78)` | `rgba(140, 175, 255, 0.055)` | Cards, over the paper |
| `--color-box` | `rgba(31, 91, 255, 0.045)` | `rgba(140, 175, 255, 0.065)` | A box inside a page or a card: a quote, a command |
| `--color-surface` | `#FFFFFF` | `#161D2B` | Text fields and menus, where no paper shows through |
| `--color-surface-2` | `#EDF1F8` | `#1C2536` | A control on a field, and the letter of a feed |
| `--color-selected` | `rgba(31, 91, 255, 0.1)` | `rgba(92, 140, 255, 0.18)` | Where you are: a nav link, a menu item |
| `--color-border` | `rgba(11, 31, 77, 0.12)` | `rgba(160, 190, 255, 0.13)` | Hairlines between rows and around cards |
| `--color-border-strong` | `rgba(11, 31, 77, 0.2)` | `rgba(160, 190, 255, 0.22)` | Outlines of buttons, and the card that is open |
| `--color-border-control` | `#788494` | `#6B7A93` | Outlines of fields, checkboxes and choices |
| `--color-text` | `#0F1729` | `#E3E9F2` | Titles, body text and links |
| `--color-text-secondary` | `#3A465A` | `#B8C2D0` | Longer text under a title |
| `--color-text-muted` | `#566273` | `#97A3B4` | Help text and the small line under a row |
| `--color-primary` | `#1F5BFF` | `#1F5BFF` | The one filled button on a page |
| `--color-primary-hover` | `#1A4FE0` | `#1A4FE0` | That button under the pointer |
| `--color-primary-active` | `#1743C0` | `#1743C0` | That button while it is pressed |
| `--color-on-primary` | `#FFFFFF` | `#FFFFFF` | Text on it |
| `--color-current` | `#1F5BFF` | `#7FA6FF` | The page and the tab you are on: the icon, and the line under the tab |
| `--color-accent` | `#1A4FE0` | `#8AB4FF` | What you pressed or chose, and the icon of a plain notice |
| `--color-accent-wash` | `rgba(31, 91, 255, 0.12)` | `rgba(31, 91, 255, 0.28)` | Behind it |
| `--color-focus` | `#1A4FE0` | `#7FB2FF` | The ring around the element that has the focus |
| `--color-mark` | `#D6E2FF` | `#1D3FA8` | The highlighter behind a word |
| `--color-ok` | `#236642` | `#6CBF8B` | It worked |
| `--color-warn` | `#8A5300` | `#E0B062` | Look at this |
| `--color-ok-wash` | `#DCF0E3` | `rgba(108, 191, 139, 0.12)` | Behind a message that it worked |
| `--color-warn-wash` | `#FFF0D2` | `#3A2E12` | Behind a warning |
| `--color-danger` | `#A32D24` | `#FF9A8F` | It failed, or this removes something |
| `--color-urgent` | `#A32D24` | `#FF9A8F` | The tag “Act now” |
| `--color-urgent-wash` | `rgba(224, 62, 48, 0.13)` | `rgba(224, 62, 48, 0.24)` | Behind it |
| `--color-topic-1` | `#6B3A12` | `#F6D6BD` | The tag of the first topic. The colours repeat after the sixth |
| `--color-topic-1-wash` | `#F8E3D2` | `#5A3820` | Behind it |
| `--color-topic-2` | `#28492F` | `#CBE6D2` | The second topic |
| `--color-topic-2-wash` | `#DDEBDD` | `#2C4735` | Behind it |
| `--color-topic-3` | `#5C4212` | `#F3DFAF` | The third topic |
| `--color-topic-3-wash` | `#F7E9C6` | `#574621` | Behind it |
| `--color-topic-4` | `#4A3260` | `#E3D3F2` | The fourth topic |
| `--color-topic-4-wash` | `#E8DFF0` | `#46345A` | Behind it |
| `--color-topic-5` | `#1D4668` | `#C8E0F5` | The fifth topic |
| `--color-topic-5-wash` | `#DBE8F3` | `#28445C` | Behind it |
| `--color-topic-6` | `#6B2C48` | `#F5D2DF` | The sixth topic |
| `--color-topic-6-wash` | `#F6DFE7` | `#5A2F43` | Behind it |
| `--color-tag` | `#3A465A` | `#C9D3E2` | Every other tag, such as “Update” or “Other” |
| `--color-tag-wash` | `#E4EAF4` | `#2A3446` | Behind it |

## Change a colour, or add a theme

- A colour: edit its line in `src/Tokama/Styles/Shared/Tokens/Themes/light.css` or `dark.css`. Nothing else changes.
- A theme: add one file beside them that sets every name above. It appears on the Appearance menu by itself.
- Text must stay readable: 4.5 to 1 against its ground, 3 to 1 for the outline of a control.
- Then run the tests. `ColoursPageTests` fails and says how to write this page and its two pictures again. Never edit them by hand.

A few colours are made from these and are not listed: the wash behind a message is its colour at 12 %, and a hover is the text colour at 6 % (`tokens.css`). The logo and the mascot keep their own colours in every theme. They are not covered by the license.
