# Can't open G80 Apps?

**G80 Apps** is free, open-source software and is not code-signed with a paid Apple or Microsoft developer certificate. Because of that, macOS and Windows show a warning the first time you open it.

You only need to allow it once. Follow the steps for your computer below.

---

## macOS (macOS 15 Sequoia and later)

> **Note:** On macOS 15 and later, Control-clicking (right-clicking) the app and choosing **Open** no longer works for unsigned apps. Use **System Settings** instead.

1. Download `G80-Apps-Installer-<version>.dmg` and double-click it to open it.
2. Drag **G80 Apps** onto the **Applications** folder icon in that window.

   [screenshot: DMG window showing G80 Apps dragged onto Applications]

3. Open your **Applications** folder and double-click **G80 Apps** once (macOS will block it).
4. Click **Done** (or **OK**) on the warning popup.

   [screenshot: macOS warning popup saying G80 Apps was not opened]

5. Open **System Settings** (from the Apple menu in the top-left corner).
6. Click **Privacy & Security** in the left sidebar.
7. Scroll down to the **Security** section.
8. Click **Open Anyway** next to the message saying **G80 Apps** was blocked.

   [screenshot: System Settings Privacy & Security showing the Open Anyway button]

9. Enter your Mac password (or use Touch ID) to confirm.
10. Click **Open Anyway** again if prompted.

After this, **G80 Apps** opens normally from **Applications**.

---

## Windows 11

### 1. Keep the download in your browser

1. Download `G80-Apps-Installer-<version>-windows.zip`.
2. If your browser says the file "isn't commonly downloaded" or may be dangerous, click the `...` menu next to the download.
3. Click **Keep**.
4. If a second confirmation box appears, click **Show more**, then click **Keep anyway**.

   [screenshot: Browser download warning with Keep and Keep anyway]

5. Right-click the downloaded `.zip` file and click **Extract All...**.
6. Click **Extract** to unpack the **G80 Apps** folder.
7. Open the **G80 Apps** folder and double-click **G80 Apps.exe**.

### 2. Allow through Windows SmartScreen

1. When the blue **Windows protected your PC** window appears, click **More info**.

   [screenshot: Windows SmartScreen dialog showing More info]

2. Click **Run anyway**.

   [screenshot: Windows SmartScreen dialog showing Run anyway]

After doing this once, **G80 Apps.exe** opens normally.

### 3. If Smart App Control blocks it

If Windows shows **Smart App Control blocked an app that may be unsafe** instead of the **More info** screen, **there is no per-app override or "Run anyway" button**.

Fresh Windows 11 installations often have **Smart App Control** turned on, which blocks all unsigned apps. Turning off Smart App Control allows unsigned apps to run, **but Microsoft does not let you turn it back on again without reinstalling Windows**.

Read Microsoft's official FAQ before changing that setting:
https://support.microsoft.com/windows/smart-app-control-frequently-asked-questions-285ea03d-fa88-4d56-882e-6698afdb7003

[screenshot: Windows Smart App Control blocked dialog]
