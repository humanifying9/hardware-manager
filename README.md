# PC Pulse

A tiny Windows tray app that shows why your PC is slow.

<img src="preview.png" width="320" alt="PC Pulse window">

## Install

Needs [Python 3](https://www.python.org/downloads/). Download this repo, then run in its folder:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1
```

Press **Ctrl+Alt+L** when things lag to save what was happening.

## C# version

No Python needed. Run `csharp\build.ps1`, then `csharp\PCPulse.exe`. Windows Smart App Control may block it.

## License

[MIT](LICENSE)
