# Privacy

Your images stay on your PC. PicKit opens, edits and saves them there, and never uploads them. The one exception is a screenshot you choose to add to a bug report. It does use the internet for a few other things, and this page lists all of them.

PicKit is distributed through [publik](https://publikhq.com), and you need a free publik account to use it. publik's own handling of what it receives is covered by [publik's privacy policy](https://publikhq.com/privacy).

## What PicKit sends

| When | Where | What |
|---|---|---|
| The first time it opens | publik | A random install ID, PicKit's version, and that this is a Windows PC with an x64 chip. Not the PC's name |
| You sign in | publik | Whatever you enter on publik's own sign-in page, which is shown inside PicKit and keeps nothing on your PC. PicKit doesn't read it. publik's policy covers that page, including any analytics on it |
| The sign-in page is showing | Microsoft | The page is shown with Microsoft Edge WebView2, a part of Windows, which can make its own requests, such as SmartScreen safety checks |
| Each time it opens | publik | This PC's publik key, to check you're still signed in. PicKit can't open without this check, so it needs an internet connection |
| Each time it opens, then every 30 minutes | publik | A usage count: PicKit opened, or is still running. It has a random ID, PicKit's version and the kind of PC, and is linked to your publik account |
| You send a bug report | publik, and the people who build PicKit | What you typed, any screenshots you added, your email address if you gave one, and the lines shown under "Also sent" on the page |
| You drag in an image from a web page, and the browser passes along only its address | The site the image is on | A request for that image |

There's nothing in a usage count about your images: no file names, no content, and no list of what you did.

Like any website, publik also sees the internet address requests come from.

## Turning usage counts off

In Settings, under Privacy, turn off **Share usage counts with publik**. This one setting covers every publik app on your PC. Setting the environment variable `DO_NOT_TRACK` to `1` does the same.

The sign-in check can't be turned off.

## Bug reports

Nothing is sent until you press **Send Report**, and the page shows everything that will go. PicKit never adds a picture by itself. Screenshots you choose are made smaller first, which also removes their location and camera details.

## What's kept on your PC

- `%LOCALAPPDATA%\PicKit` holds settings, recent files, unsaved screenshots and a log. None of it is sent anywhere. Uninstalling removes it.
- `%LOCALAPPDATA%\publik\apps\pickit.json` holds this PC's publik key. Uninstalling removes it.
- `%LOCALAPPDATA%\publik` also holds the random ID and the usage count setting, which other publik apps share, so uninstalling PicKit leaves them.
