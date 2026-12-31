# Design

## The boards in `screens/`

Every screen of the app and the extension, one HTML file for each state that helps to understand it. Open
`screens/index.html` in a browser from a clone of the repo: the boards use the app's own fonts and pictures. An app
board shows light or dark with `?theme=dark` and follows the window's width. An extension board follows the device's
theme.

They are written by a test from the running app, with made-up rows, no outside service and a made-up version number.
Don't edit them by hand. After a change to a page, a style or the extension, write them again and commit them with the
change:

```
dotnet test --project tests/Tokama.Tests -- --filter-method '*BoardTests.Write_the_boards' --explicit only
```

It needs Playwright's Chromium, as the other browser tests do. `BoardTests` also runs with the other tests and fails,
naming the files, when a board is not what the app shows now.

A new state gets a line in `tests/Tokama.Tests/Design/BoardList*.cs`. Boards hold what the server and the page's own
scripts put on screen at that moment; they don't run.

## New ideas

A screen that doesn't exist yet is drawn first, here beside this file. When it is built, its boards are written from
the app and the drawing is deleted.

`AppIcon.dc.html` and `Brand.dc.html` are the art and the brand. They are drawings and stay.
