import AppKit
import ServiceManagement

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate, SettingsBridge {
    private var overlay: OverlayManager!
    private let settingsWC = SettingsWindowController()
    private var statusItem: NSStatusItem!
    private var monitors: [Any] = []

    // click-rhythm state
    private var clicks = 0
    private var lastShown = Date.distantPast
    private var seqIndex = 0

    // update check
    private var updateTimer: Timer?
    private var latestVersion: String?
    private var updatesOn = true

    private let arabic: NumberFormatter = {
        let f = NumberFormatter()
        f.locale = Locale(identifier: "ar_EG")
        return f
    }()

    func applicationDidFinishLaunching(_ note: Notification) {
        WebFactory.registerFonts()
        overlay = OverlayManager()
        settingsWC.bridge = self
        setupStatusItem()

        // Global monitor = clicks in other apps (no special permission needed for mouse-down).
        // Local monitor = clicks inside our own settings window.
        if let g = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown], handler: { _ in
            MainActor.assumeIsolated { self.onClick() }
        }) { monitors.append(g) }
        if let l = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown], handler: { e in
            MainActor.assumeIsolated { self.onClick() }
            return e
        }) { monitors.append(l) }

        if !UserDefaults.standard.bool(forKey: "didOnboard") {
            UserDefaults.standard.set(true, forKey: "didOnboard")
            settingsWC.show()
        }

        verifyVersionComparison()

        // Check for updates at launch, then every 24h
        updatesOn = Store.shared.settings.checkUpdates
        scheduleUpdateCheck()
    }

    // MARK: - Update check

    private func scheduleUpdateCheck() {
        checkForUpdates()
        updateTimer = Timer.scheduledTimer(withTimeInterval: 24 * 60 * 60, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.checkForUpdates() }
        }
    }

    private func checkForUpdates() {
        guard Store.shared.settings.checkUpdates,
              let url = URL(string: "https://api.github.com/repos/mohseenjamall/az-zikr/releases/latest") else { return }

        var request = URLRequest(url: url)
        request.setValue("AZZikr", forHTTPHeaderField: "User-Agent")

        Task { @MainActor in
            do {
                let (data, _) = try await URLSession.shared.data(for: request)
                guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let tagName = json["tag_name"] as? String else {
                    NSLog("AZZikr: update check: invalid response")
                    return
                }
                let latest = tagName.hasPrefix("v") ? String(tagName.dropFirst()) : tagName
                if isVersionNewer(latest, than: currentAppVersion()) { latestVersion = latest }
            } catch {
                NSLog("AZZikr: update check failed: \(error)")
            }
        }
    }

    private func currentAppVersion() -> String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0.0"
    }

    private func isVersionNewer(_ latest: String, than current: String) -> Bool {
        let l = latest.split(separator: ".").compactMap { Int($0) }
        let c = current.split(separator: ".").compactMap { Int($0) }
        let maxCount = max(l.count, c.count)
        for i in 0..<maxCount {
            let lv = i < l.count ? l[i] : 0
            let cv = i < c.count ? c[i] : 0
            if lv != cv { return lv > cv }
        }
        return false
    }

    // Self-check for version comparison (runs once in DEBUG)
    private func verifyVersionComparison() {
        #if DEBUG
        struct Test { let a, b: String; let expect: Bool }
        let tests: [Test] = [
            Test(a: "1.0.10", b: "1.0.9", expect: true),   // 1.0.10 > 1.0.9
            Test(a: "1.0.2",  b: "1.0.2", expect: false),  // equal = no notice
            Test(a: "1.0.2",  b: "1.0.2.0", expect: false), // 1.0.2 == 1.0.2.0
            Test(a: "2.0.0",  b: "1.9.9", expect: true),   // major bump
            Test(a: "1.1.0",  b: "1.0.9", expect: true),   // minor bump
            Test(a: "1.0.0",  b: "1.0.1", expect: false),  // older
        ]
        for t in tests {
            let result = isVersionNewer(t.a, than: t.b)
            assert(result == t.expect, "Version check failed: \(t.a) > \(t.b) expected \(t.expect) got \(result)")
        }
        NSLog("AZZikr: version comparison self-check passed")
        #endif
    }

    @objc private func openReleasesPage() {
        if let url = URL(string: "https://github.com/mohseenjamall/az-zikr/releases/latest") {
            NSWorkspace.shared.open(url)
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        settingsWC.show()
        return true
    }

    // MARK: clicks

    private func onClick() {
        let s = Store.shared.settings
        guard s.enabled else { return }
        clicks += 1
        switch s.mode {
        case "nth": guard clicks % max(2, s.nth) == 0 else { return }
        case "sec":
            guard Date().timeIntervalSince(lastShown) >= Double(max(1, s.sec)) else { return }
        default: break
        }
        lastShown = Date()
        showBubble(at: NSEvent.mouseLocation)
    }

    private func nextZikr() -> String {
        let list = Store.shared.settings.azkar.filter(\.on).map(\.t)
        guard !list.isEmpty else { return "أستغفر الله" }
        if Store.shared.settings.order == "rand" { return list.randomElement()! }
        defer { seqIndex += 1 }
        return list[seqIndex % list.count]
    }

    private func showBubble(at p: NSPoint) {
        present(at: p, text: nextZikr())
        Store.shared.increment()
        if settingsWC.isOpen { settingsWC.pushCount(Store.shared.count) }
    }

    private func present(at p: NSPoint, text: String) {
        let s = Store.shared.settings
        if s.pos == "fixed" { overlay.showFixed(onScreenAt: p, text: text, settings: s) }
        else { overlay.show(at: p, text: text, settings: s) }
    }

    // MARK: SettingsBridge

    func settingsChanged() {
        clicks = 0
        lastShown = .distantPast
        refreshStatusIcon()
        // check again only when the toggle is switched back on, not on every settings save
        let on = Store.shared.settings.checkUpdates
        if on && !updatesOn { checkForUpdates() }
        updatesOn = on
    }

    func testBubble() {
        // Show it just above the pointer, even if paused or throttled.
        let p = NSEvent.mouseLocation
        present(at: NSPoint(x: p.x, y: p.y + 24), text: nextZikr())
    }

    func resetCount() { Store.shared.resetCount() }

    var launchAtLogin: Bool { SMAppService.mainApp.status == .enabled }

    func setLaunchAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            NSLog("AZZikr: login item change failed: \(error)")
        }
    }

    // MARK: menu bar

    private func setupStatusItem() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.button?.toolTip = "AZ Zikr"
        let menu = NSMenu()
        menu.delegate = self
        statusItem.menu = menu
        refreshStatusIcon()
    }

    private func refreshStatusIcon() {
        statusItem.button?.image = AZBrand.menuBarImage(dimmed: !Store.shared.settings.enabled)
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let s = Store.shared
        let n = arabic.string(from: NSNumber(value: s.currentCount())) ?? "\(s.count)"
        let header = NSMenuItem(title: "ذكرت الله النهارده: \(n)", action: nil, keyEquivalent: "")
        header.isEnabled = false
        menu.addItem(header)
        menu.addItem(.separator())

        // Update notice (right under header area)
        if let latest = latestVersion, Store.shared.settings.checkUpdates {
            let updateItem = NSMenuItem(title: "فيه تحديث \(latest)", action: #selector(openReleasesPage), keyEquivalent: "")
            updateItem.target = self
            menu.addItem(updateItem)
            menu.addItem(.separator())
        }

        let toggle = NSMenuItem(title: s.settings.enabled ? "إيقاف مؤقت" : "تشغيل",
                                action: #selector(toggleEnabled), keyEquivalent: "")
        toggle.target = self
        menu.addItem(toggle)
        let settings = NSMenuItem(title: "الإعدادات…", action: #selector(openSettings), keyEquivalent: ",")
        settings.target = self
        menu.addItem(settings)
        menu.addItem(.separator())
        let quit = NSMenuItem(title: "خروج", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        menu.addItem(quit)
    }

    @objc private func toggleEnabled() {
        Store.shared.settings.enabled.toggle()
        settingsChanged()
        settingsWC.pushEnabled(Store.shared.settings.enabled)
    }

    @objc private func openSettings() { settingsWC.show() }
}
