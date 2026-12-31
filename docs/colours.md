# Colours

Tokama has two themes, Light and Night. They use the same names, and every colour on a screen comes from one of them. A stylesheet outside `src/Tokama/Styles/Shared/Tokens/` never holds a colour of its own; a test fails when one does.

Pick a colour by what it is for, not by how it looks: an error is `--color-danger` in both themes, even though the two reds differ.

![The colours of the Light theme](colours-light.svg)

![The colours of the Night theme](colours-dark.svg)

## The values as text

| Name | Light | Night | Used for |
|---|---|---|---|
| `--color-bg` | `#FCFBF8` | `#1A1918` | The page itself, and the phone tab bar |
| `--color-veil` | `rgba(252, 251, 248, 0.22)` | `rgba(26, 25, 24, 0.22)` | Over the grain of the paper, so that it stays soft |
| `--color-side` | `rgba(52, 56, 40, 0.03)` | `rgba(255, 250, 240, 0.022)` | The side bar, over the paper |
| `--color-card` | `rgba(255, 255, 255, 0.62)` | `rgba(255, 250, 240, 0.035)` | Cards, over the paper |
| `--color-box` | `rgba(55, 53, 47, 0.04)` | `rgba(255, 250, 240, 0.045)` | A box inside a page or a card: a quote, a command |
| `--color-surface` | `#FFFFFF` | `#242220` | Text fields and menus, where no paper shows through |
| `--color-surface-2` | `#F1F0EC` | `#2A2826` | A control on a field, and the letter of a feed |
| `--color-selected` | `rgba(55, 53, 47, 0.08)` | `rgba(255, 250, 240, 0.085)` | Where you are: a nav link, a menu item |
| `--color-border` | `rgba(55, 53, 47, 0.11)` | `rgba(255, 250, 240, 0.1)` | Hairlines between rows and around cards |
| `--color-border-strong` | `rgba(55, 53, 47, 0.18)` | `rgba(255, 250, 240, 0.18)` | Outlines of buttons, and the card that is open |
| `--color-border-control` | `#8C8A83` | `#7F7C76` | Outlines of fields, checkboxes and choices |
| `--color-text` | `#37352F` | `#DEDBD5` | Titles, body text and links |
| `--color-text-secondary` | `#5F5D57` | `#B0ADA6` | Longer text under a title |
| `--color-text-muted` | `#6B6963` | `#A3A099` | Help text and the small line under a row |
| `--color-primary` | `#1F5BFF` | `#1F5BFF` | The one filled button on a page, and the current tab's icon on a phone |
| `--color-primary-hover` | `#1A4FE0` | `#1A4FE0` | That button under the pointer |
| `--color-primary-active` | `#1743C0` | `#1743C0` | That button while it is pressed |
| `--color-on-primary` | `#FFFFFF` | `#FFFFFF` | Text on it |
| `--color-accent` | `#1666B8` | `#7DB6F5` | What you pressed or chose, and the icon of a plain notice |
| `--color-accent-wash` | `rgba(35, 131, 226, 0.13)` | `rgba(35, 131, 226, 0.24)` | Behind it |
| `--color-focus` | `#2383E2` | `#4C9BEA` | The ring around the element that has the focus |
| `--color-mark` | `#F7E9C6` | `#574621` | The highlighter behind a word |
| `--color-ok` | `#256B45` | `#6CBF8B` | It worked |
| `--color-warn` | `#8A5300` | `#E0B062` | Look at this |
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
| `--color-tag` | `#4B4943` | `#D8D5CE` | Every other tag, such as “Update” or “Other” |
| `--color-tag-wash` | `#E8E6E1` | `#403E3A` | Behind it |

## Change a colour, or add a theme

- A colour: edit its line in `src/Tokama/Styles/Shared/Tokens/Themes/light.css` or `dark.css`. Nothing else changes.
- A theme: add one file beside them that sets every name above. It appears on the Appearance menu by itself.
- Text must stay readable: 4.5 to 1 against its ground, 3 to 1 for the outline of a control.
- Then run the tests. `ColoursPageTests` fails and says how to write this page and its two pictures again. Never edit them by hand.

A few colours are made from these and are not listed: the wash behind a message is its colour at 12 %, and a hover is the text colour at 6 % (`tokens.css`). The logo and the mascot keep their own colours in every theme. They are not covered by the license.
