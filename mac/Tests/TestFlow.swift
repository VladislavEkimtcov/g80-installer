// The screens, headless: the same paths the reference's tests/test_flow.py walks.
import Foundation

final class EjectLog {
    var mounts: [String] = []
}

func makeFlow(_ env: TestEnv, _ name: String, drives: String, cardFrom: String?, source: String? = nil) -> (Flow, EjectLog, String) {
    let work = env.scratch("flow_\(name)")
    let cfg = FS.join(work, "cfg")
    let drivesDir = FS.join(work, "drives")
    try? FS.mkdirs(drivesDir)
    let card = FS.join(drivesDir, drives)
    copyTree(cardFrom ?? "", card)
    let log = EjectLog()
    let flow = Flow(configDir: cfg, listDrives: { Drives.listFake(drivesDir) }, eject: { log.mounts.append($0) },
                    overrideSource: source ?? FS.join(env.spec, "vectors", "source"), today: { "2026-12-17" })
    return (flow, log, card)
}

func flowTests(_ t: T, _ env: TestEnv) {
    let mapCard = FS.join(env.spec, "vectors", "card", "map_first_arm", "before")

    t.section("flow: map card, welcome to done")
    var (flow, ejects, card) = makeFlow(env, "map", drives: "GENESIS_SD", cardFrom: mapCard)
    t.eq(flow.state, .welcome, "starts on the welcome screen")
    flow.nextFromWelcome(background: false)
    t.eq(flow.state, .card, "the one drive is picked by itself")
    var s = flow.cardSummary()
    t.eq(s.title, Texts.t("card_title_map"), "called a map card")
    t.eq(s.swLine, Texts.t("card_sw_line", ["sw": "DH.USA.SOP.10.031"]), "software version from the card's own XML")
    t.eq(s.carLine, Texts.t("card_car_none"), "car not set up yet")
    t.eq(flow.appOptions.map { $0.id }, ["carplay", "q20"], "CarPlay first")
    t.eq(flow.selectedAppIds, ["carplay"], "CarPlay ticked by default")
    t.ok(s.canContinue && s.blockerText == nil, "Continue enabled")
    t.ok(s.canRemove, "Remove Apps offered (a core is in the source)")
    flow.toggleApp("q20", true)
    t.eq(flow.plan?.armAction, "install", "the plan arms the card (car not set up)")
    t.ok(flow.startInstall(background: false), "Install starts")
    t.eq(flow.state, .done, "done screen (\(flow.errorMessage))")
    t.eq(flow.doneMessage, Texts.t("done_update_needed"), "done: the car needs the update")
    t.eq(ejects.mounts, [card], "ejected once, after the checks")
    t.eq(flow.applyReport?.apps ?? [], ["carplay", "q20"], "the card holds both apps")
    t.ok((flow.applyReport?.verifiedFiles ?? 0) > 20, "every written file re-read (\(flow.applyReport?.verifiedFiles ?? 0))")
    t.eq((try? Card.state(card))?.state, "armed", "card armed")
    t.ok(FS.isFile(FS.join(card, "Documents", "keep", "save.txt")), "Documents/ untouched")
    t.ok(((try? FS.listdir(card)) ?? []).allSatisfy { !$0.hasPrefix("._") }, "no ._ files")

    t.section("flow: the same card again (already armed with this core)")
    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.eq(flow.state, .card, "card screen")
    t.eq(flow.selectedAppIds, ["carplay", "q20"], "apps on the card are ticked")
    t.eq(flow.plan?.armAction, nil, "not armed again")
    flow.toggleApp("q20", false)
    t.ok(flow.startInstall(background: false), "Install starts")
    t.eq(flow.state, .done, "done")
    // not armed again, but still armed from the first run: the car will offer the update, so say so
    t.eq(flow.applyReport?.armAction, nil, "not armed again")
    t.eq((try? Card.state(card))?.state, "armed", "the card is still armed from the first run")
    t.eq(flow.doneMessage, Texts.t("done_update_needed"), "done: the car will still offer the update")
    t.eq((try? Card.state(card))?.apps ?? [], ["carplay"], "q20 removed, CarPlay kept")

    t.section("flow: installed versions and the update offer")
    let rec = (try? JSON.parse(FS.readData(FS.join(card, "g80apps", "carplay", ".package.json")))) as? [String: Any]
    t.eq(rec?["version"] as? String, "1.2.0", "the card records CarPlay 1.2.0")
    // the car ran the update (the card's own root files back, STATE disarmed) and reports an older system;
    // the card holds an older CarPlay
    let inst = FS.join(card, "g80apps", ".installer")
    for f in (try? FS.listdir(FS.join(inst, "stash"))) ?? [] {
        try? FS.writePlain(FS.join(card, f), (try? FS.readData(FS.join(inst, "stash", f))) ?? Data())
    }
    let stp = FS.join(inst, "STATE")
    try? FS.writePlain(stp, Data(((try? FS.readTextReplacing(stp)) ?? "").replacingOccurrences(of: "state armed", with: "state disarmed").utf8))
    var m = rec ?? [:]
    m["version"] = "1.1.0"
    try? FS.writePlain(FS.join(card, "g80apps", "carplay", ".package.json"), Data(JSON.dumpsPython(m).utf8))
    let rd = FS.join(card, "g80probe", "install_20261214_100000_1")
    try? FS.writePlain(FS.join(rd, "RESULT_CODE"), Data("installed\n".utf8))
    try? FS.writePlain(FS.join(rd, "REPORT.txt"), Data("this card installs shell 1.0.2, launcher 1.4.0\n".utf8))
    flow.startOver()
    flow.nextFromWelcome(background: false)
    s = flow.cardSummary()
    t.eq(s.updates, [Texts.t("card_update_line", ["name": Texts.t("card_update_system_name"), "old": "1.4.0", "new": "1.5.0"]),
                     Texts.t("card_update_line", ["name": "CarPlay", "old": "1.1.0", "new": "1.2.0"])], "updates offered: system and CarPlay")
    t.eq(s.primaryText, Texts.t("btn_update_card"), "the main button says Update this card")
    t.ok(flow.appOptions.first { $0.id == "carplay" }?.isUpdate == true, "CarPlay's row is an update")
    t.eq(flow.plan?.armAction, "install", "the system update arms the card")
    t.ok(flow.startInstall(background: false), "Update starts")
    t.eq(flow.doneMessage, Texts.t("done_update_needed"), "done: the car needs the update")
    flow.startOver()
    flow.nextFromWelcome(background: false)
    s = flow.cardSummary()
    t.eq(s.updates, [], "after the update: the card carries the newest, nothing more to offer")
    t.eq(s.primaryText, Texts.t("btn_continue"), "and the button says Continue again")

    t.section("flow: Remove Apps from my car")
    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.ok(flow.startRemove(background: false), "Remove starts")
    t.eq(flow.state, .done, "done (\(flow.errorMessage))")
    t.eq(flow.applyReport?.armAction, "restore", "armed for restore")
    t.eq(flow.applyReport?.apps ?? [], ["carplay"], "apps kept on the card")
    t.ok(((try? FS.readTextReplacing(FS.join(card, "g80apps", ".installer", "STATE"))) ?? "").contains("action restore"), "STATE says restore")
    t.eq(Recognize.installedVersion(FS.join(card, "g80apps", "carplay")), "1.2.0", "Remove keeps the recorded version")

    t.section("flow: backup and report")
    flow.startOver()
    flow.nextFromWelcome(background: false)
    flow.openBackup()
    t.eq(flow.state, .backup, "backup screen")
    t.ok(!flow.startBackup(FS.join(card, "inside", "deeper"), background: false), "a folder inside the card is refused")
    t.eq(flow.backupError, Texts.t("backup_err_inside_card"), "with the plain reason")
    let bdir = FS.join(env.scratch("backup_out"), "G80 card backup")
    t.ok(flow.startBackup(bdir, background: false), "backup starts")
    t.ok(flow.backupDone && flow.backupCount > 20, "backup done (\(flow.backupCount) files)")
    t.eq(manifest(bdir), manifest(card), "the backup is the card")
    let rep = FS.join(env.scratch("report"), "r.zip")
    _ = try? flow.saveReport(rep)
    let rz = try? ZipReader(path: rep)
    t.ok(rz?.entries.contains { $0.filename == "installer_log/installer.log" } ?? false, "report has the installer log")
    flow.back()

    t.section("flow: blank USB stick and blank SD card")
    (flow, ejects, card) = makeFlow(env, "usb", drives: "USB_STICK", cardFrom: nil)
    flow.nextFromWelcome(background: false)
    s = flow.cardSummary()
    t.eq(s.title, Texts.t("card_title_blank"), "called a USB stick or blank card")
    t.ok(s.notes.contains(Texts.t("card_usb_note")), "the USB warning is shown")
    let cp = flow.appOptions.first { $0.id == "carplay" }
    t.ok(cp != nil && cp!.allowed && cp!.reason == nil, "CarPlay allowed on USB with a warning")
    t.ok(flow.selectedAppIds.isEmpty, "nothing ticked by default on USB")
    t.eq(s.blockerText, Texts.t("card_select_one"), "asks to tick an app")
    flow.toggleApp("carplay", true)
    t.ok(flow.selectedAppIds.contains("carplay"), "CarPlay can be ticked")
    t.eq(flow.plan?.blockers ?? [], [], "no blocker when CarPlay is ticked on USB")
    t.ok(flow.plan?.warnings.contains(Texts.t("card_usb_note")) ?? false, "USB warning recorded in plan")
    flow.toggleApp("q20", true)
    t.ok(flow.startInstall(background: false), "Install starts")
    t.eq(flow.state, .done, "done (\(flow.errorMessage))")
    t.ok(FS.isFile(FS.join(card, ".lge.upgrade.xml")) && FS.isFile(FS.join(card, Card.defaultVerName)), "root files from the templates")

    let sdCard = env.scratch("blank_sd_card")
    let sdFlow = Flow(configDir: env.scratch("blank_sd_cfg"),
                      listDrives: { [Drive(mount: sdCard, label: "BLANK_SD", fs: "FAT32", sizeBytes: 32_000_000_000, freeBytes: 30_000_000_000, device: "/dev/disk4s1", kindHint: "sd")] },
                      eject: { _ in }, overrideSource: FS.join(env.spec, "vectors", "source"), today: { "2026-12-17" })
    sdFlow.nextFromWelcome(background: false)
    let sdSummary = sdFlow.cardSummary()
    t.eq(sdSummary.title, Texts.t("card_title_blank_sd"), "blank SD card uses SD title")
    t.ok(sdSummary.notes.contains(Texts.t("card_sd_note")), "SD warning is shown")
    t.ok(sdFlow.selectedAppIds.contains("carplay"), "CarPlay ticked by default on SD card")
    t.ok(sdSummary.canContinue && (sdFlow.plan?.blockers.isEmpty ?? false), "Continue enabled on blank SD card")
    t.ok(sdFlow.plan?.warnings.contains(Texts.t("card_sd_note")) ?? false, "SD warning recorded in plan")
    t.ok(sdFlow.startInstall(background: false), "Install on blank SD card starts")
    t.eq(sdFlow.state, .done, "blank SD card install done")
    sdFlow.startOver()
    sdFlow.nextFromWelcome(background: false)
    t.eq(sdFlow.cardSummary().title, Texts.t("card_title_apps_sd"), "apps SD card uses SD title")
    t.ok(sdFlow.cardSummary().notes.contains(Texts.t("card_sd_note")), "apps SD card keeps SD warning")

    t.section("flow: an empty source (the owner's published source before any release is listed)")
    let emptySrc = env.scratch("empty_source")
    let emptyIdx = Data("{\"format\": 1, \"name\": \"Empty\", \"updated\": \"2026-12-14T06:46:00Z\", \"packages\": []}\n".utf8)
    try? FS.writePlain(FS.join(emptySrc, "index.json"), emptyIdx)
    // signed with the platform's TEST key by the reference (the Mac port verifies, it never signs)
    if let plat = env.platform {
        let (rc, out) = run("/usr/bin/env", ["python3", "-c", """
import sys; sys.path.insert(0, sys.argv[1] + '/g80card'); import g80card
seed = bytes.fromhex([l.strip() for l in open(sys.argv[1] + '/tests/vectors/index/test.seed.hex') if l.strip() and not l.startswith('#')][0])
open(sys.argv[2] + '/key.pub', 'w').write(g80card.pubkey_text(seed))
open(sys.argv[2] + '/index.json.minisig', 'w').write(g80card.sign_minisig(seed, open(sys.argv[2] + '/index.json', 'rb').read()))
""", plat, emptySrc])
        if rc == 0 {
            (flow, ejects, card) = makeFlow(env, "empty", drives: "GENESIS_SD", cardFrom: mapCard)
            flow.nextFromWelcome(background: false)
            flow.startInstall(background: false)
            let named = Flow(configDir: env.scratch("empty_cfg"), listDrives: { [Drive(mount: card, label: "GENESIS_SD", fs: "FAT32", sizeBytes: 0, freeBytes: 0, device: "x", kindHint: "sd")] },
                             eject: { _ in }, overrideSource: emptySrc, today: { "2026-12-17" })
            named.nextFromWelcome(background: false)
            let es = named.cardSummary()
            t.eq(named.state, .card, "the card screen")
            t.eq(es.onCardLine, Texts.t("card_on_card_apps", ["apps": "CarPlay"]), "apps on the card by their own names, not ids")
            t.eq(es.blockerText, Texts.t("card_no_apps_available"), "says no apps came from the sources")
            t.ok(!es.canContinue, "Continue off")
        } else {
            t.skip("signing the empty source: \(out)")
        }
    } else {
        t.skip("no g80-platform for the TEST key")
    }

    t.section("flow: refusals and errors")
    let magic = env.scratch("magic_src")
    copyTree(mapCard, magic)
    try? FS.writePlain(FS.join(magic, "AppUpgrade.oem"), Data("oem".utf8))
    (flow, ejects, card) = makeFlow(env, "magic", drives: "MAGIC", cardFrom: magic)
    flow.nextFromWelcome(background: false)
    t.eq(flow.state, .error, "a magic card goes to the error screen")
    t.eq(flow.errorTitle, Texts.t("refusal_magic_title"), "with the magic-card words")
    flow.back()
    t.eq(flow.state, .insert, "Try again goes back to the card picker")

    let broken = env.scratch("broken_source")
    copyTree(FS.join(env.spec, "vectors", "source"), broken)
    try? FS.writePlain(FS.join(broken, "q20-1.1.0.g80pkg"), Data("not a zip".utf8))
    (flow, ejects, card) = makeFlow(env, "dlfail", drives: "USB_STICK", cardFrom: nil, source: broken)
    flow.nextFromWelcome(background: false)
    flow.toggleApp("q20", true)
    flow.startInstall(background: false)
    t.eq(flow.state, .error, "a bad download stops before the card is touched")
    t.eq(flow.errorMessage, Texts.t("err_download", ["name": "Twenty Questions"]), "in plain words")
    t.ok(!FS.exists(FS.join(card, "g80apps")), "the stick is unchanged")
    t.eq(ejects.mounts.count, 0, "not ejected")

    // The system refusing a write (a locked card mounts read-only: "Read-only file system") reaches the person
    // as err_write, which names the lock switch, not as "something unexpected". Stand-in: a file where the
    // card's Documents folder goes, so creating the folder fails inside the system call.
    let blocked = env.scratch("blocked_src")
    copyTree(mapCard, blocked)
    try? FS.remove(FS.join(blocked, "Documents"))
    try? FS.writePlain(FS.join(blocked, "Documents"), Data("not a folder".utf8))
    (flow, ejects, card) = makeFlow(env, "blocked", drives: "GENESIS_SD", cardFrom: blocked)
    flow.nextFromWelcome(background: false)
    flow.startInstall(background: false)
    t.eq(flow.state, .error, "a write the system refuses goes to the error screen")
    t.eq(flow.errorMessage, Texts.t("err_write"), "with the lock-switch words (err_write)")
    t.eq(ejects.mounts.count, 0, "not ejected")

    // feature: flow.fail_safe
    // While the person reads the card screen another card goes into the slot (here: a magic card): nothing is
    // written to it, and Try again goes back to picking the card.
    (flow, ejects, card) = makeFlow(env, "swap", drives: "GENESIS_SD", cardFrom: mapCard)
    flow.nextFromWelcome(background: false)
    try? FS.writePlain(FS.join(card, "AppUpgrade.oem"), Data("oem".utf8))
    t.ok(flow.startInstall(background: false), "Install starts on the swapped card")
    t.eq(flow.state, .error, "the swap is noticed before the first write")
    t.eq(flow.errorMessage, Texts.t("err_drive"), "asks to put the card in again (err_drive)")
    t.ok(!FS.exists(FS.join(card, "g80apps")), "nothing written to the other card")
    t.eq(ejects.mounts.count, 0, "not ejected")
    flow.back()
    t.eq(flow.state, .insert, "Try again: pick the card again")

    // feature: card.eject_option
    t.section("flow: eject after install checkbox")
    (flow, ejects, card) = makeFlow(env, "noeject", drives: "GENESIS_SD", cardFrom: mapCard)
    t.ok(flow.ejectAfterInstall, "eject after install is checked by default")
    flow.nextFromWelcome(background: false)
    flow.setEjectAfterInstall(false)
    t.ok(!flow.ejectAfterInstall, "can be unchecked")
    var sawEjectStep = false
    flow.onEvent = { ev in
        if ev.kind == "progress", (ev.data["text"] as? String) == Texts.t("prep_step_eject") {
            sawEjectStep = true
        }
    }
    t.ok(flow.startInstall(background: false), "Install starts without eject")
    t.eq(flow.state, .done, "done without eject")
    t.eq(ejects.mounts.count, 0, "not ejected when unchecked")
    t.eq(flow.ejectWarning, nil, "no eject warning when skipped")
    t.ok(!sawEjectStep, "no eject progress step when skipped")
    flow.startOver()
    t.ok(!flow.ejectAfterInstall, "stays unchecked across Start over")
    flow.nextFromWelcome(background: false)
    t.ok(flow.startRemove(background: false), "Remove starts without eject")
    t.eq(flow.state, .done, "remove done without eject")
    t.eq(ejects.mounts.count, 0, "remove does not eject when unchecked")
    flow.setEjectAfterInstall(true)
    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.ok(flow.startInstall(background: false), "Install starts with eject re-enabled")
    t.eq(ejects.mounts, [card], "ejected once when checked again")

    // feature: card.factory_block
    t.section("flow: the factory update on the card is blocked")
    (flow, ejects, card) = makeFlow(env, "block", drives: "GENESIS_SD", cardFrom: mapCard)
    let xml = FS.join(card, Factory.xml), insDir = FS.join(card, "g80apps", ".installer")
    let factoryXml = try! FS.readData(xml)
    func carDisarms() {     // what the car's installer does: checks the stash against STATE, puts it back
        for (n, h) in Card.parseStateFile(FS.join(insDir, "STATE")).stash {
            let from = FS.join(insDir, "stash", n)
            t.eq(try? Hash.sha256File(from), h, "the car accepts stash/\(n)")
            try? FS.writePlain(FS.join(card, n), try! FS.readData(from))
            try? FS.remove(from)
        }
        let p = FS.join(insDir, "STATE")
        try? FS.writePlain(p, Data(try! FS.readTextReplacing(p).replacingOccurrences(of: "state armed", with: "state disarmed").utf8))
    }
    flow.nextFromWelcome(background: false)
    t.eq(flow.cardSummary().blockFactory, true, "ticked by default")
    t.eq(flow.cardSummary().blockFactoryNote, Texts.t("card_block_factory_on"), "and says what it does")
    for round in 1...2 {
        t.ok(flow.startInstall(background: false), "install \(round)")
        t.eq(flow.state, .done, "done \(round) (\(flow.errorMessage))")
        t.eq(Recognize.readXmlVersion(xml), "DH.USA.SOP.10.032", "our own update is offered")
        t.eq(try? Factory.state(card), "blocked", "the card's own one is not")
        carDisarms()
        t.eq(Recognize.readXmlVersion(xml), "DH.USA.SOP.10.000", "still blocked after the car")
        flow.startOver()
        flow.nextFromWelcome(background: false)
        t.eq(flow.cardInfo?.cardSwVersion, "DH.USA.SOP.10.031", "the true version is shown")
    }
    flow.setBlockFactoryUpdate(false)
    t.eq(flow.cardSummary().blockFactoryNote, Texts.t("card_block_factory_off"), "unticked: a warning")
    t.ok(flow.startInstall(background: false), "install without the block")
    t.ok(flow.doneMessage.contains(Texts.t("done_factory_open")), "the done screen warns")
    carDisarms()
    t.eq(try? FS.readData(xml), factoryXml, "the card's own manifest is back byte for byte")
    t.ok(!FS.exists(FS.join(card, Factory.backup)), "no copy left behind")
    try! Factory.block(card)
    try? FS.remove(FS.join(card, Factory.backup))
    t.throwsError("a lost original is refused", contains: "is lost") { try Factory.unblock(card) }

    t.section("flow: sources (TOFU)")
    let cfgOnly = env.scratch("flow_sources")
    let sf = Flow(configDir: cfgOnly, listDrives: { [] }, eject: { _ in }, today: { "2026-12-17" })
    sf.openSources()
    t.eq(sf.sourcesList.count, 1, "only the default source")
    sf.previewSource(FS.join(env.spec, "vectors", "source"), background: false)
    t.eq(sf.pendingSource?.name, "G80 Test Source", "the source's name shown")
    t.eq(sf.pendingSource?.keyId.count, 16, "with its key id")
    t.ok(!sf.confirmAddSource(trusted: false), "not added without the trust tick")
    t.eq(sf.sourceError, Texts.t("sources_need_trust"), "asks for the tick")
    t.ok(sf.confirmAddSource(trusted: true), "added with it")
    t.eq(sf.sourcesList.count, 2, "listed")
    let saved = (try? FS.readTextReplacing(FS.join(cfgOnly, "sources.json"))) ?? ""
    t.ok(saved.hasPrefix("[\n  {\n    \"key_id\": \"") && saved.hasSuffix("}\n]\n"), "sources.json in the reference's format")
    let added = sf.sourcesList[1]
    let line = pySplitLines(added.pubkeyText ?? "")[1]
    for (name, pub) in [("other comment", "untrusted comment: x\n\(line)\n"), ("CRLF", "untrusted comment: x\r\n\(line)\r\n")] {
        t.ok((try? Sources.add(added.url, pubkey: pub, name: nil, configDir: cfgOnly)) != nil, "the same key is no key change: \(name)")
    }
    let otherKey = FS.join(env.spec, "vectors", "source", "community.json")
    let listedKey = ((loadJSON(otherKey)["sources"] as? [[String: Any]])?.first?["pubkey"] as? String) ?? ""
    t.ok((try? Sources.add(added.url, pubkey: "untrusted comment: x\n\(listedKey)\n", name: nil, configDir: cfgOnly)) == nil, "another key is refused")
    t.ok(sf.removeConfiguredSource(added.url), "removed")
    t.eq(sf.sourcesList.count, 1, "gone")
    sf.previewSource("https://", background: false)
    t.ok(sf.sourceError != nil, "a bad address says so in plain words (\(sf.sourceError ?? ""))")

    t.section("flow: third-party sources")
    let lf = Flow(configDir: env.scratch("flow_listed"), listDrives: { [] }, eject: { _ in },
                  overrideSource: FS.join(env.spec, "vectors", "source"), today: { "2026-12-17" })
    lf.openSources(background: false)
    t.eq(lf.listedSources?.map { $0.name } ?? [], ["Sam's G80 Apps"], "the list is shown")
    t.ok(!lf.isSourceOn(lf.listedSources![0].url) && lf.sourcesList.count == 1, "and nothing on it is on")
    sf.openSources(background: false)
    t.ok(sf.listedSources == nil && !sf.listedLoading && sf.state == .sources, "no list: only a line on the screen")

    let two = env.scratch("flow_two")
    let first = env.scratch("two_first"), second = env.scratch("two_second"), drives = env.scratch("two_drives")
    copyTree(FS.join(env.spec, "vectors", "source"), first)
    copyTree(FS.join(env.spec, "vectors", "source"), second)
    try? FS.mkdirs(FS.join(drives, "USB_STICK"))
    _ = try? Sources.add(first, pubkey: nil, name: "First", configDir: two)
    _ = try? Sources.add(second, pubkey: nil, name: "Second", configDir: two)
    let tf = Flow(configDir: two, listDrives: { Drives.listFake(drives) }, eject: { _ in }, today: { "2026-12-17" })
    tf.nextFromWelcome(autoPoll: false, background: false)
    tf.pollDrives(background: false)
    t.eq(tf.appOptions.map { $0.sourceName ?? "" }, ["First", "First"], "the same apps in two added sources: the first one's")
    try? FS.remove(second)
    tf.selectDrive(tf.drives[0], background: false)
    t.eq(tf.appOptions.count, 2, "an added source that is gone stops nothing")
    t.ok(tf.cardSummary().notes.contains(Texts.t("card_source_failed", ["name": "Second"])), "and is named on the card screen")
    try? FS.remove(first)
    tf.selectDrive(tf.drives[0], background: false)
    t.ok(tf.state == .error, "no source left at all: the error screen")

    // feature: card.app_order
    t.section("flow: app order (drag, persist, remove, reset)")
    (flow, ejects, card) = makeFlow(env, "order", drives: "GENESIS_SD", cardFrom: mapCard)
    flow.nextFromWelcome(background: false)
    t.eq(flow.appOptions.map { $0.id }, ["carplay", "q20"], "default order is alphabetical")
    t.ok(!flow.customAppOrder, "no custom order initially")
    t.ok(flow.plan?.appOrder == nil, "no .order.json planned without dragging")
    flow.toggleApp("q20", true)
    t.ok(flow.startInstall(background: false), "install default order")
    let orderPath = FS.join(card, "g80apps", ".order.json")
    t.ok(!FS.exists(orderPath), "no .order.json written when not reordered")

    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.ok(flow.moveApp("q20", to: 0), "drag q20 to first")
    t.eq(flow.appOptions.map { $0.id }, ["q20", "carplay"], "appOptions updated")
    t.ok(flow.customAppOrder, "custom order enabled")
    t.eq(flow.plan?.appOrder ?? [], ["q20", "carplay"], "plan carries custom order")
    t.ok(flow.startInstall(background: false), "install custom order")
    let savedOrd = (try? JSON.parse(FS.readData(orderPath))) as? [String: Any]
    t.eq(savedOrd?["order"] as? [String] ?? [], ["q20", "carplay"], ".order.json written and verified")

    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.ok(flow.customAppOrder, "re-inspect keeps custom order flag")
    t.eq(flow.appOptions.map { $0.id }, ["q20", "carplay"], "re-inspect loads saved order")

    t.ok(flow.startRemove(background: false), "Remove Apps keeps .order.json")
    let keptOrd = (try? JSON.parse(FS.readData(orderPath))) as? [String: Any]
    t.eq(keptOrd?["order"] as? [String] ?? [], ["q20", "carplay"], ".order.json preserved across Remove Apps")

    flow.startOver()
    flow.nextFromWelcome(background: false)
    t.ok(flow.resetAppOrder(), "Reset A-Z clears custom order")
    t.ok(!flow.customAppOrder, "custom order cleared")
    t.eq(flow.appOptions.map { $0.id }, ["carplay", "q20"], "back to alphabetical")
    t.ok(flow.startInstall(background: false), "install after reset")
    t.ok(!FS.exists(orderPath), ".order.json removed after Reset A-Z")
}
