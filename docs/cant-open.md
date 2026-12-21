# Can't open G80 Apps?

**G80 Apps** is free, open-source software and is not code-signed with a paid Apple or Microsoft developer certificate. Because of that, macOS and Windows show a warning the first time you open it.

You only need to allow it once. Follow the steps for your computer below.

---

## macOS (macOS 15 Sequoia and later)

> **Note:** On macOS 15 and later, Control-clicking (right-clicking) the app and choosing **Open** no longer works for unsigned apps. Use **System Settings** instead.

1. Download `G80-Apps-Installer-<version>.dmg` and double-click it to open it.
2. Drag **G80 Apps** onto the **Applications** folder icon in that window.

   <img src="screens/cant-open/mac_0_dmg_window.png" alt="The G80 Apps Installer window: drag G80 Apps onto Applications" width="480">

3. Open your **Applications** folder and double-click **G80 Apps** once. macOS blocks it and says
   **"G80 Apps" Not Opened**.
4. Click **Done**. (Not **Move to Trash**.)

   <img src="screens/cant-open/mac_1_not_opened.png" alt="&quot;G80 Apps&quot; Not Opened, with Done and Move to Trash" width="320">

5. Open **System Settings** (from the Apple menu in the top-left corner).
6. Click **Privacy & Security** in the left sidebar.
7. Scroll down to the **Security** section.
8. Next to **"G80 Apps" was blocked to protect your Mac**, click **Open Anyway**.

   <img src="screens/cant-open/mac_2_open_anyway.png" alt="Privacy &amp; Security: &quot;G80 Apps&quot; was blocked, Open Anyway" width="560">

9. A box asks **Open "G80 Apps"?** Click **Open Anyway**: the middle button. The blue button is
   **Move to Trash**; do not click that one.

   <img src="screens/cant-open/mac_3_open_dialog.png" alt="Open &quot;G80 Apps&quot;? with Move to Trash, Open Anyway and Done" width="320">

10. Enter your Mac password (or use Touch ID) if it asks.

After this, **G80 Apps** opens normally from **Applications**. It also keeps itself up to date: when a new
version is out it downloads it quietly, the bottom corner of its window says **Updating on restart**, and the
next time you open it you have the new version, with no warning to go through again.

---

## Windows 10 and 11

### 1. Keep the download in your browser

1. Download `G80-Apps-Windows.exe`. It is the whole app: one file, nothing to unpack or install, and it runs
   on the .NET Framework that comes with Windows.
2. If your browser says the file "isn't commonly downloaded" or may be dangerous, click the `...` menu next to the download.
3. Click **Keep**.
4. If a second confirmation box appears, click **Show more**, then click **Keep anyway**.

   [screenshot: Browser download warning with Keep and Keep anyway]

5. Move `G80-Apps-Windows.exe` to where you want to keep it, for example your **Desktop**. (Not into
   *Program Files*: the app updates itself in the folder it is in.)
6. Double-click **G80-Apps-Windows.exe**.

### 2. Allow through Windows SmartScreen

1. When the blue **Windows protected your PC** window appears, click **More info**.

   [screenshot: Windows SmartScreen dialog showing More info]

2. Click **Run anyway**.

   [screenshot: Windows SmartScreen dialog showing Run anyway]

After doing this once, **G80-Apps-Windows.exe** opens normally. It also keeps itself up to date: when a new
version is out it downloads it quietly, the bottom of its window says **Updating on restart**, and the next
time you open it you have the new version, with no warning to go through again.

### 3. If Smart App Control blocks it

If Windows shows **Smart App Control blocked an app that may be unsafe** instead of the **More info** screen, **there is no per-app override or "Run anyway" button**.

Fresh Windows 11 installations often have **Smart App Control** turned on, which blocks all unsigned apps. Turning off Smart App Control allows unsigned apps to run, **but Microsoft does not let you turn it back on again without reinstalling Windows**.

Read Microsoft's official FAQ before changing that setting:
https://support.microsoft.com/windows/smart-app-control-frequently-asked-questions-285ea03d-fa88-4d56-882e-6698afdb7003

[screenshot: Windows Smart App Control blocked dialog]
