"""Tkinter desktop GUI for G80 Apps Installer."""

from functools import partial
from pathlib import Path
import tkinter as tk
from tkinter import filedialog, font as tkfont, messagebox, ttk
from typing import Callable, Dict, List, Optional, Union
import webbrowser

from .flow import Flow, format_bytes, list_fake_drives, make_fake_eject
from .texts import t


# feature: ui.screens, ui.big_type
class G80App:
    """Single-window ttk UI driving a headless Flow instance."""

    def __init__(
        self,
        root: tk.Tk,
        flow: Flow,
        *,
        enable_timers: bool = True,
    ) -> None:
        self.root = root
        self.flow = flow
        self._enable_timers = enable_timers
        self._destroyed = False
        self._after_ids: List[str] = []

        self._rendered_state: Optional[str] = None
        self._primary_button: Optional[ttk.Button] = None
        self._wrap_labels: List[ttk.Label] = []

        # Live widget refs updated without full rebuild on progress/poll ticks
        self._insert_body_frame: Optional[ttk.Frame] = None
        self._prep_bar: Optional[ttk.Progressbar] = None
        self._prep_label: Optional[ttk.Label] = None
        self._backup_bar: Optional[ttk.Progressbar] = None
        self._backup_label: Optional[ttk.Label] = None
        self._backup_btn: Optional[ttk.Button] = None
        self._backup_back_btn: Optional[ttk.Button] = None
        self._backup_dir_var = tk.StringVar(value=str(self.flow.default_backup_dir()))
        self._source_url_var = tk.StringVar()
        self._source_trust_var = tk.BooleanVar(value=False)
        self._app_vars: Dict[str, tk.BooleanVar] = {}
        self._eject_after_install_var = tk.BooleanVar(value=self.flow.eject_after_install)
        self._block_factory_var = tk.BooleanVar(value=self.flow.block_factory_update)
        self._report_status_var = tk.StringVar()

        self._configure_window()
        self._configure_fonts_and_styles()

        self._container = ttk.Frame(self.root, padding=(36, 28))
        self._container.pack(fill="both", expand=True)
        self._container.bind("<Configure>", self._on_resize)

        self.root.protocol("WM_DELETE_WINDOW", self._on_close)
        self.root.bind("<Return>", self._on_return_key)

        self.render()
        if self._enable_timers:
            self._schedule_event_poll()
            self._schedule_drive_poll()

    def _configure_window(self) -> None:
        self.root.title(t("app_title"))
        self.root.minsize(900, 650)
        if not self.root.geometry().startswith(("9", "1")):
            self.root.geometry("940x680")
        self.root.resizable(True, True)

    def _configure_fonts_and_styles(self) -> None:
        self._fonts = {
            "title": tkfont.Font(root=self.root, name="G80Title", family="TkDefaultFont", size=24, weight="bold"),
            "heading": tkfont.Font(root=self.root, name="G80Heading", family="TkDefaultFont", size=20, weight="bold"),
            "body": tkfont.Font(root=self.root, name="G80Body", family="TkDefaultFont", size=18),
            "body_bold": tkfont.Font(root=self.root, name="G80BodyBold", family="TkDefaultFont", size=18, weight="bold"),
            "btn": tkfont.Font(root=self.root, name="G80Button", family="TkDefaultFont", size=18, weight="bold"),
            "sec_btn": tkfont.Font(root=self.root, name="G80SecButton", family="TkDefaultFont", size=18),
        }
        self.style = ttk.Style(self.root)
        self.style.configure("Title.TLabel", font=self._fonts["title"])
        self.style.configure("Heading.TLabel", font=self._fonts["heading"])
        self.style.configure("Body.TLabel", font=self._fonts["body"])
        self.style.configure("BodyBold.TLabel", font=self._fonts["body_bold"])
        self.style.configure("Primary.TButton", font=self._fonts["btn"], padding=(24, 14))
        self.style.configure("Secondary.TButton", font=self._fonts["sec_btn"], padding=(18, 12))
        self.style.configure("Link.TButton", font=self._fonts["sec_btn"], padding=(14, 10))
        self.style.configure("G80.TCheckbutton", font=self._fonts["body"], padding=(8, 8))

    def _current_wrap(self) -> int:
        w = self._container.winfo_width()
        if w <= 100:
            return 800
        return max(520, w - 88)

    def _on_resize(self, _event: tk.Event) -> None:
        wrap = self._current_wrap()
        for lbl in list(self._wrap_labels):
            if lbl.winfo_exists():
                lbl.configure(wraplength=wrap)

    def _on_return_key(self, _event: tk.Event) -> None:
        focused = self.root.focus_get()
        if isinstance(focused, ttk.Button):
            if str(focused.cget("state")) != "disabled":
                focused.invoke()
            return
        if self._primary_button is not None and self._primary_button.winfo_exists():
            if str(self._primary_button.cget("state")) != "disabled":
                self._primary_button.invoke()

    # feature: flow.busy_close
    def _on_close(self) -> None:
        if self.flow.is_busy():
            messagebox.showwarning(t("app_title"), t("prep_busy_close"), parent=self.root)
            return
        self.destroy()

    def destroy(self) -> None:
        if self._destroyed:
            return
        self._destroyed = True
        for aid in self._after_ids:
            try:
                self.root.after_cancel(aid)
            except tk.TclError:
                pass
        self._after_ids.clear()
        try:
            self.root.destroy()
        except tk.TclError:
            pass

    def _schedule_event_poll(self) -> None:
        if self._destroyed:
            return
        self.process_events()
        aid = self.root.after(80, self._schedule_event_poll)
        self._after_ids.append(aid)

    def _schedule_drive_poll(self) -> None:
        if self._destroyed:
            return
        if self.flow.state == "insert" and not self.flow.loading_card:
            self.flow.poll_drives(background=True)
        aid = self.root.after(1000, self._schedule_drive_poll)
        self._after_ids.append(aid)

    def process_events(self) -> None:
        """Consume queued FlowEvents and update the visible screen."""
        events = self.flow.drain_events()
        if not events:
            return
        need_full_render = False
        for ev in events:
            if ev.kind in (
                "state_changed",
                "source_preview",
                "listed_sources",
                "source_added",
                "backup_done",
                "error",
            ):
                need_full_render = True
            elif ev.kind == "drives_updated":
                if self.flow.state == "insert":
                    self._refresh_insert_drives()
            elif ev.kind == "progress":
                self._update_progress_widgets(ev.data)
            elif ev.kind == "report_saved":
                path_str = str(ev.data.get("path", ""))
                self._report_status_var.set(t("report_saved", path=path_str))
        if need_full_render:
            self.render()

    def _update_progress_widgets(self, data: Dict[str, object]) -> None:
        frac = float(data.get("fraction", 0.0) or 0.0)
        text = str(data.get("text", ""))
        if self.flow.state == "preparing":
            if self._prep_bar is not None and self._prep_bar.winfo_exists():
                self._prep_bar.configure(value=frac * 100.0)
            if self._prep_label is not None and self._prep_label.winfo_exists():
                self._prep_label.configure(text=text)
        elif self.flow.state == "backup":
            if self._backup_bar is not None and self._backup_bar.winfo_exists():
                self._backup_bar.configure(value=frac * 100.0)
            if self._backup_label is not None and self._backup_label.winfo_exists():
                self._backup_label.configure(text=text)

    def _clear_container(self) -> None:
        self._primary_button = None
        self._wrap_labels.clear()
        self._insert_body_frame = None
        self._prep_bar = None
        self._prep_label = None
        self._backup_bar = None
        self._backup_label = None
        self._backup_btn = None
        self._backup_back_btn = None
        for child in self._container.winfo_children():
            child.destroy()

    def _add_label(
        self,
        parent: tk.Misc,
        text: str,
        *,
        style: str = "Body.TLabel",
        pady: tuple = (0, 10),
        padx: tuple = (0, 0),
    ) -> ttk.Label:
        lbl = ttk.Label(
            parent,
            text=text,
            style=style,
            wraplength=self._current_wrap(),
            justify="left",
        )
        lbl.pack(anchor="w", fill="x", pady=pady, padx=padx)
        self._wrap_labels.append(lbl)
        return lbl

    def _make_bottom_bar(
        self,
        *,
        back_cmd: Optional[Callable[[], None]] = None,
        back_text: Optional[str] = None,
        primary_text: Optional[str] = None,
        primary_cmd: Optional[Callable[[], None]] = None,
        primary_enabled: bool = True,
        extra_left: Optional[List[tuple]] = None,
    ) -> ttk.Frame:
        ttk.Separator(self._container, orient="horizontal").pack(
            fill="x", side="bottom", pady=(12, 16)
        )
        # Note: pack bottom bar below separator by packing bar first at side="bottom"
        # wait: if separator is packed second at side="bottom", separator appears ABOVE bar!
        return self._build_bottom_bar_order(
            back_cmd=back_cmd,
            back_text=back_text,
            primary_text=primary_text,
            primary_cmd=primary_cmd,
            primary_enabled=primary_enabled,
            extra_left=extra_left,
        )

    def _build_bottom_bar_order(
        self,
        *,
        back_cmd: Optional[Callable[[], None]],
        back_text: Optional[str],
        primary_text: Optional[str],
        primary_cmd: Optional[Callable[[], None]],
        primary_enabled: bool,
        extra_left: Optional[List[tuple]],
    ) -> ttk.Frame:
        # Remove the separator added before and pack in proper bottom-up order
        children = self._container.winfo_children()
        if children and isinstance(children[-1], ttk.Separator):
            children[-1].destroy()

        bar = ttk.Frame(self._container)
        bar.pack(fill="x", side="bottom", pady=(8, 0))
        ttk.Separator(self._container, orient="horizontal").pack(
            fill="x", side="bottom", pady=(14, 10)
        )

        if back_cmd is not None:
            btn_back = ttk.Button(
                bar,
                text=back_text or t("btn_back"),
                style="Secondary.TButton",
                command=back_cmd,
            )
            btn_back.pack(side="left", padx=(0, 12))

        if extra_left:
            for label_text, cmd in extra_left:
                btn_extra = ttk.Button(
                    bar, text=label_text, style="Secondary.TButton", command=cmd
                )
                btn_extra.pack(side="left", padx=(0, 12))

        if primary_text is not None and primary_cmd is not None:
            btn_pri = ttk.Button(
                bar,
                text=primary_text,
                style="Primary.TButton",
                command=primary_cmd,
                state="normal" if primary_enabled else "disabled",
            )
            btn_pri.pack(side="right")
            self._primary_button = btn_pri

        return bar

    def _make_scrollable_body(self) -> ttk.Frame:
        bg = self.style.lookup("TFrame", "background") or ""
        wrapper = ttk.Frame(self._container)
        wrapper.pack(fill="both", expand=True)

        canvas = tk.Canvas(wrapper, highlightthickness=0, bd=0, bg=bg if bg else None)
        scrollbar = ttk.Scrollbar(wrapper, orient="vertical", command=canvas.yview)
        inner = ttk.Frame(canvas)

        inner_id = canvas.create_window((0, 0), window=inner, anchor="nw")
        canvas.configure(yscrollcommand=scrollbar.set)

        def _on_inner_config(_e: tk.Event) -> None:
            canvas.configure(scrollregion=canvas.bbox("all"))

        def _on_canvas_config(e: tk.Event) -> None:
            canvas.itemconfigure(inner_id, width=e.width)

        inner.bind("<Configure>", _on_inner_config)
        canvas.bind("<Configure>", _on_canvas_config)

        canvas.pack(side="left", fill="both", expand=True)
        scrollbar.pack(side="right", fill="y")
        return inner

    def render(self) -> None:
        """Render the current Flow state onto the window."""
        if self._destroyed:
            return
        self._clear_container()
        st = self.flow.state
        self._rendered_state = st

        if st == "welcome":
            self._render_welcome()
        elif st == "insert":
            self._render_insert()
        elif st == "card":
            self._render_card()
        elif st == "backup":
            self._render_backup()
        elif st == "sources":
            self._render_sources()
        elif st == "preparing":
            self._render_preparing()
        elif st == "done":
            self._render_done()
        elif st == "error":
            self._render_error()

        if self._primary_button is not None and str(self._primary_button.cget("state")) != "disabled":
            self._primary_button.focus_set()

    # --- Screen renderers ---

    def _render_welcome(self) -> None:
        self._build_bottom_bar_order(
            back_cmd=None,
            back_text=None,
            primary_text=t("btn_next"),
            primary_cmd=lambda: self.flow.next_from_welcome(background=True),
            primary_enabled=True,
            extra_left=[(t("btn_sources"), self.flow.open_sources)],
        )
        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        self._add_label(body, t("welcome_title"), style="Title.TLabel", pady=(12, 20))
        self._add_label(body, t("welcome_body"), style="Body.TLabel", pady=(0, 16))
        self._add_label(body, t("welcome_hint"), style="Body.TLabel", pady=(0, 16))

    def _render_insert(self) -> None:
        self._build_bottom_bar_order(
            back_cmd=self.flow.back,
            back_text=t("btn_back"),
            primary_text=None,
            primary_cmd=None,
            primary_enabled=False,
            extra_left=None,
        )
        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        self._add_label(body, t("insert_title"), style="Title.TLabel", pady=(8, 16))
        self._add_label(body, t("insert_body"), style="Body.TLabel", pady=(0, 20))

        self._insert_body_frame = ttk.Frame(body)
        self._insert_body_frame.pack(fill="both", expand=True)
        self._refresh_insert_drives()

    def _refresh_insert_drives(self) -> None:
        frame = self._insert_body_frame
        if frame is None or not frame.winfo_exists():
            return
        for child in frame.winfo_children():
            child.destroy()

        if self.flow.loading_card:
            self._add_label(frame, t("insert_loading"), style="BodyBold.TLabel", pady=(12, 12))
            pb = ttk.Progressbar(frame, mode="indeterminate")
            pb.pack(fill="x", pady=(8, 12))
            pb.start(15)
            return

        drives = self.flow.drives
        if not drives:
            self._add_label(frame, t("insert_waiting"), style="BodyBold.TLabel", pady=(12, 12))
            return

        prompt_key = "insert_found_one" if len(drives) == 1 else "insert_pick_many"
        self._add_label(frame, t(prompt_key), style="BodyBold.TLabel", pady=(4, 14))

        for drv in drives:
            kind_txt = (
                t("drive_kind_sd") if drv.kind_hint == "sd" else t("drive_kind_usb")
            )
            label_txt = drv.label or Path(drv.mount).name or drv.mount
            btn_text = t(
                "insert_drive_btn",
                label=label_txt,
                kind=kind_txt,
                size=format_bytes(drv.size_bytes),
            )
            btn = ttk.Button(
                frame,
                text=btn_text,
                style="Primary.TButton" if len(drives) == 1 else "Secondary.TButton",
                command=partial(self.flow.select_drive, drv, background=True),
            )
            btn.pack(anchor="w", fill="x", pady=(0, 12))
            if len(drives) == 1:
                self._primary_button = btn

    def _render_card(self) -> None:
        summary = self.flow.card_summary()
        bar = self._build_bottom_bar_order(
            back_cmd=self.flow.back,
            back_text=t("btn_back"),
            primary_text=summary.get("primary_text") or t("btn_continue"),
            primary_cmd=lambda: self.flow.start_install(background=True),
            primary_enabled=bool(summary.get("can_continue")),
            extra_left=None,
        )
        # feature: card.eject_option
        self._eject_after_install_var.set(self.flow.eject_after_install)
        ttk.Checkbutton(
            bar,
            text=t("card_eject_after_install"),
            variable=self._eject_after_install_var,
            style="G80.TCheckbutton",
            command=lambda: self.flow.set_eject_after_install(
                bool(self._eject_after_install_var.get())
            ),
        ).pack(side="right", padx=(0, 18))

        body = self._make_scrollable_body()
        self._add_label(body, summary.get("title", ""), style="Title.TLabel", pady=(0, 12))
        self._add_label(body, summary.get("sw_line", ""), style="Body.TLabel", pady=(0, 4))
        self._add_label(body, summary.get("car_line", ""), style="Body.TLabel", pady=(0, 4))
        self._add_label(body, summary.get("on_card_line", ""), style="Body.TLabel", pady=(0, 12))

        for note in summary.get("notes", []):
            self._add_label(body, note, style="BodyBold.TLabel", pady=(0, 10))

        # feature: card.factory_block
        if summary.get("block_factory") is not None:
            self._block_factory_var.set(bool(summary["block_factory"]))
            ttk.Checkbutton(
                body,
                text=t("card_block_factory"),
                variable=self._block_factory_var,
                style="G80.TCheckbutton",
                command=lambda: self.flow.set_block_factory_update(bool(self._block_factory_var.get())),
            ).pack(anchor="w", pady=(4, 2))
            self._add_label(
                body,
                summary["block_factory_note"],
                style="Body.TLabel" if summary["block_factory"] else "BodyBold.TLabel",
                pady=(0, 12),
                padx=(20, 0),
            )

        updates = summary.get("updates") or []
        if updates:
            self._add_label(body, t("card_updates_heading"), style="Heading.TLabel", pady=(4, 6))
            for line in updates:
                self._add_label(body, line, style="BodyBold.TLabel", pady=(0, 4), padx=(20, 0))
            self._add_label(body, t("card_updates_nudge"), style="Body.TLabel", pady=(4, 12))

        self._apps_heading_row: Optional[ttk.Frame] = None
        apps_hdr = ttk.Frame(body)
        apps_hdr.pack(fill="x", pady=(8, 4))
        ttk.Label(apps_hdr, text=t("card_apps_heading"), style="Heading.TLabel").pack(side="left")
        if summary.get("custom_order"):
            ttk.Button(
                apps_hdr,
                text=t("btn_sort_az"),
                style="Link.TButton",
                command=self.flow.reset_app_order,
            ).pack(side="right")

        if len(self.flow.app_options) >= 2:
            self._add_label(body, t("card_apps_order_hint"), style="Body.TLabel", pady=(0, 6))

        # feature: card.app_order
        self._app_vars.clear()
        apps_list = tk.Frame(body, highlightthickness=0, bd=0)
        apps_list.pack(fill="x", pady=(0, 4))
        default_bg = self.style.lookup("TFrame", "background") or apps_list.cget("bg")
        apps_list.configure(bg=default_bg)
        drop_bar = tk.Frame(apps_list, bg="#2b6cb0", height=3)
        row_items: List[tuple] = []
        drag_state: Dict[str, object] = {"id": None, "start": -1, "target": -1}

        def _row_target(y_root: int, start_idx: int) -> tuple:
            others = [(i, rf) for i, (_aid, rf) in enumerate(row_items) if i != start_idx]
            target = 0
            for _i, rf in others:
                mid = rf.winfo_rooty() + rf.winfo_height() / 2.0
                if y_root > mid:
                    target += 1
            if not others:
                return 0, 0
            if target == 0:
                line_y = others[0][1].winfo_y() - 1
            else:
                prev_rf = others[target - 1][1]
                line_y = prev_rf.winfo_y() + prev_rf.winfo_height() - 1
            return target, max(0, line_y)

        def _on_drag_start(app_id: str, idx: int, _event: tk.Event) -> None:
            if len(row_items) < 2:
                return
            drag_state["id"] = app_id
            drag_state["start"] = idx
            drag_state["target"] = idx
            row_items[idx][1].configure(highlightthickness=2, highlightbackground="#2b6cb0")

        def _on_drag_motion(event: tk.Event) -> None:
            if drag_state["id"] is None:
                return
            start_idx = int(drag_state["start"])  # type: ignore[arg-type]
            target, line_y = _row_target(event.y_root, start_idx)
            drag_state["target"] = target
            drop_bar.place(x=0, y=line_y, relwidth=1.0, height=3)
            drop_bar.lift()

        def _on_drag_end(_event: tk.Event) -> None:
            app_id = drag_state["id"]
            if app_id is None:
                return
            start_idx = int(drag_state["start"])  # type: ignore[arg-type]
            target_idx = int(drag_state["target"])  # type: ignore[arg-type]
            drag_state["id"] = None
            drop_bar.place_forget()
            if 0 <= start_idx < len(row_items):
                row_items[start_idx][1].configure(highlightthickness=0)
            if target_idx != start_idx:
                self.flow.move_app(str(app_id), target_idx)

        for idx, opt in enumerate(self.flow.app_options):
            checked = opt.id in self.flow.selected_app_ids
            var = tk.BooleanVar(value=checked)
            self._app_vars[opt.id] = var
            if opt.is_update:
                row_txt = t(
                    "card_app_row_update",
                    name=opt.name,
                    old=opt.installed_version,
                    version=opt.version,
                    size=format_bytes(opt.size_bytes),
                )
            else:
                row_txt = t(
                    "card_app_row",
                    name=opt.name,
                    version=opt.version,
                    size=format_bytes(opt.size_bytes),
                )
            row_frame = tk.Frame(apps_list, bg=default_bg, highlightthickness=0, bd=0, pady=2)
            row_frame.pack(fill="x", anchor="w")
            handle = tk.Label(
                row_frame,
                text="\u2261",
                font=self._fonts["heading"],
                bg=default_bg,
                fg="#666666",
                cursor="sb_v_double_arrow" if len(self.flow.app_options) >= 2 else "",
                padx=8,
            )
            handle.pack(side="left", anchor="n", pady=(4, 0))
            content = ttk.Frame(row_frame)
            content.pack(side="left", fill="x", expand=True)
            cb = ttk.Checkbutton(
                content,
                text=row_txt,
                variable=var,
                style="G80.TCheckbutton",
                state="normal" if opt.allowed else "disabled",
                command=partial(self._on_toggle_app, opt.id, var),
            )
            cb.pack(anchor="w", pady=(2, 2))
            if opt.source_name:
                self._add_label(
                    content, t("card_app_from", source=opt.source_name), style="Body.TLabel", pady=(0, 4), padx=(36, 0)
                )
            if not opt.allowed and opt.reason:
                self._add_label(
                    content,
                    opt.reason,
                    style="Body.TLabel",
                    pady=(0, 4),
                    padx=(36, 0),
                )
            for w in (row_frame, handle):
                w.bind("<ButtonPress-1>", partial(_on_drag_start, opt.id, idx))
                w.bind("<B1-Motion>", _on_drag_motion)
                w.bind("<ButtonRelease-1>", _on_drag_end)
            row_items.append((opt.id, row_frame))

        self._add_label(body, summary.get("space_line", ""), style="Body.TLabel", pady=(12, 6))
        blocker_text = summary.get("blocker_text")
        if blocker_text:
            self._add_label(body, blocker_text, style="BodyBold.TLabel", pady=(0, 10))

        links = ttk.Frame(body)
        links.pack(anchor="w", fill="x", pady=(12, 6))

        ttk.Button(
            links,
            text=t("card_link_backup"),
            style="Link.TButton",
            command=self.flow.open_backup,
        ).pack(side="left", padx=(0, 10))

        if summary.get("can_remove"):
            ttk.Button(
                links,
                text=t("card_link_remove"),
                style="Link.TButton",
                command=self._on_click_remove,
            ).pack(side="left", padx=(0, 10))

        ttk.Button(
            links,
            text=t("btn_sources"),
            style="Link.TButton",
            command=self.flow.open_sources,
        ).pack(side="left")

    def _on_toggle_app(self, app_id: str, var: tk.BooleanVar) -> None:
        self.flow.toggle_app(app_id, bool(var.get()))

    def _on_click_remove(self) -> None:
        ok = messagebox.askyesno(
            t("card_remove_confirm_title"),
            t("card_remove_confirm_body"),
            parent=self.root,
        )
        if ok:
            self.flow.start_remove(background=True)

    def _render_backup(self) -> None:
        in_prog = self.flow.backup_in_progress
        self._build_bottom_bar_order(
            back_cmd=None if in_prog else self.flow.back,
            back_text=t("btn_back"),
            primary_text=t("btn_start_backup"),
            primary_cmd=lambda: self.flow.start_backup(self._backup_dir_var.get(), background=True),
            primary_enabled=not in_prog,
            extra_left=None,
        )

        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        self._add_label(body, t("backup_title"), style="Title.TLabel", pady=(4, 12))
        self._add_label(body, t("backup_body"), style="Body.TLabel", pady=(0, 16))
        self._add_label(body, t("backup_folder_label"), style="BodyBold.TLabel", pady=(0, 6))

        row = ttk.Frame(body)
        row.pack(fill="x", pady=(0, 14))
        entry = ttk.Entry(
            row,
            textvariable=self._backup_dir_var,
            font=self._fonts["body"],
            state="disabled" if in_prog else "normal",
        )
        entry.pack(side="left", fill="x", expand=True, padx=(0, 10))
        ttk.Button(
            row,
            text=t("btn_choose_folder"),
            style="Secondary.TButton",
            state="disabled" if in_prog else "normal",
            command=self._choose_backup_folder,
        ).pack(side="right")

        self._backup_bar = ttk.Progressbar(
            body,
            mode="determinate",
            maximum=100,
            value=self.flow.backup_progress_fraction * 100.0,
        )
        self._backup_bar.pack(fill="x", pady=(10, 10))

        status_text = self.flow.backup_error or self.flow.backup_progress_text
        self._backup_label = self._add_label(
            body, status_text, style="BodyBold.TLabel" if self.flow.backup_error else "Body.TLabel"
        )

    def _choose_backup_folder(self) -> None:
        chosen = filedialog.askdirectory(
            parent=self.root,
            initialdir=str(Path.home() / "Documents"),
            title=t("backup_title"),
        )
        if chosen:
            self._backup_dir_var.set(chosen)

    # feature: sources.screen
    def _render_sources(self) -> None:
        self._build_bottom_bar_order(
            back_cmd=self.flow.back,
            back_text=t("btn_back"),
            primary_text=None,
            primary_cmd=None,
            primary_enabled=False,
            extra_left=None,
        )
        body = self._make_scrollable_body()
        self._add_label(body, t("sources_title"), style="Title.TLabel", pady=(0, 10))
        self._add_label(body, t("sources_body"), style="Body.TLabel", pady=(0, 10))

        for src in self.flow.sources_list:
            row = ttk.Frame(body)
            row.pack(fill="x", pady=(4, 6))
            tag = f" {t('sources_default_tag')}" if src.is_default else ""
            lbl = ttk.Label(
                row,
                text=f"{src.name}{tag} — {src.url}",
                style="Body.TLabel",
                wraplength=max(420, self._current_wrap() - 180),
            )
            lbl.pack(side="left", fill="x", expand=True)
            self._wrap_labels.append(lbl)
            if not src.is_default:
                ttk.Button(
                    row,
                    text=t("btn_remove_source"),
                    style="Link.TButton",
                    command=partial(self.flow.remove_configured_source, src.url),
                ).pack(side="right", padx=(10, 0))

        ttk.Separator(body, orient="horizontal").pack(fill="x", pady=(14, 12))
        self._render_third_party(body)

        ttk.Separator(body, orient="horizontal").pack(fill="x", pady=(14, 12))
        self._add_label(body, t("sources_add_heading"), style="Heading.TLabel", pady=(0, 8))
        self._add_label(body, t("sources_url_hint"), style="Body.TLabel", pady=(0, 6))

        add_row = ttk.Frame(body)
        add_row.pack(fill="x", pady=(0, 10))
        ttk.Entry(
            add_row,
            textvariable=self._source_url_var,
            font=self._fonts["body"],
        ).pack(side="left", fill="x", expand=True, padx=(0, 10))
        ttk.Button(
            add_row,
            text=t("btn_browse_folder"),
            style="Secondary.TButton",
            command=self._browse_source_folder,
        ).pack(side="left", padx=(0, 10))
        check_btn = ttk.Button(
            add_row,
            text=t("btn_check_source"),
            style="Primary.TButton" if self.flow.pending_source is None else "Secondary.TButton",
            state="disabled" if self.flow.source_checking else "normal",
            command=lambda: self.flow.preview_source(self._source_url_var.get(), background=True),
        )
        check_btn.pack(side="right")
        if self.flow.pending_source is None:
            self._primary_button = check_btn

        if not self.flow.source_from_list:
            self._render_source_check(body)

    # feature: sources.third_party
    def _render_third_party(self, body: ttk.Frame) -> None:
        self._add_label(body, t("sources_third_heading"), style="Heading.TLabel", pady=(0, 8))
        self._add_label(body, t("sources_third_body"), style="Body.TLabel", pady=(0, 10))
        listed = self.flow.listed_sources
        if not listed:
            key = "sources_third_loading" if self.flow.listed_loading else (
                "sources_third_failed" if listed is None else "sources_third_none")
            self._add_label(body, t(key), style="Body.TLabel", pady=(0, 6))
        for src in listed or []:
            self._add_label(
                body,
                t("sources_third_row", name=src.name, maintainer=src.maintainer, description=src.description),
                style="Body.TLabel",
                pady=(6, 4),
            )
            row = ttk.Frame(body)
            row.pack(anchor="w", pady=(0, 8))
            ttk.Button(
                row, text=t("btn_view_code"), style="Link.TButton", command=partial(webbrowser.open, src.repo)
            ).pack(side="left", padx=(0, 10))
            if self.flow.is_source_on(src.url):
                ttk.Label(row, text=t("sources_third_on"), style="BodyBold.TLabel").pack(side="left")
            else:
                ttk.Button(
                    row,
                    text=t("btn_turn_on"),
                    style="Secondary.TButton",
                    state="disabled" if self.flow.source_checking else "normal",
                    command=partial(self.flow.preview_listed_source, src),
                ).pack(side="left")
        if self.flow.source_from_list:
            self._render_source_check(body)

    def _render_source_check(self, body: ttk.Frame) -> None:
        """The source just checked, waiting for the trust tick, and what the last step said."""
        preview = self.flow.pending_source
        if preview is not None:
            self._add_label(body, preview.name, style="BodyBold.TLabel", pady=(8, 4))
            self._add_label(
                body,
                t("sources_key_label", key_id=preview.key_id),
                style="Body.TLabel",
                pady=(0, 6),
            )
            self._add_label(body, preview.trust_warning, style="BodyBold.TLabel", pady=(0, 8))
            self._source_trust_var.set(False)
            add_btn = ttk.Button(
                body,
                text=t("btn_turn_on" if self.flow.source_from_list else "btn_add_source"),
                style="Primary.TButton",
                state="disabled",
                command=lambda: self.flow.confirm_add_source(
                    trusted=bool(self._source_trust_var.get())
                ),
            )
            cb = ttk.Checkbutton(
                body,
                text=t("sources_trust_tick"),
                variable=self._source_trust_var,
                style="G80.TCheckbutton",
                command=lambda: add_btn.configure(
                    state="normal" if self._source_trust_var.get() else "disabled"
                ),
            )
            cb.pack(anchor="w", pady=(0, 10))
            add_btn.pack(anchor="w", pady=(0, 10))
            self._primary_button = add_btn

        msg = self.flow.source_error or self.flow.source_status
        if msg:
            self._add_label(body, msg, style="BodyBold.TLabel", pady=(8, 4))

    def _browse_source_folder(self) -> None:
        chosen = filedialog.askdirectory(parent=self.root, title=t("sources_title"))
        if chosen:
            self._source_url_var.set(chosen)

    def _render_preparing(self) -> None:
        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        title_key = (
            "prep_title_remove" if self.flow.preparing_action == "restore" else "prep_title_install"
        )
        self._add_label(body, t(title_key), style="Title.TLabel", pady=(12, 16))
        self._add_label(body, t("prep_wait_note"), style="Body.TLabel", pady=(0, 24))

        self._prep_bar = ttk.Progressbar(
            body,
            mode="determinate",
            maximum=100,
            value=self.flow.progress_fraction * 100.0,
        )
        self._prep_bar.pack(fill="x", pady=(8, 16))
        self._prep_label = self._add_label(
            body, self.flow.progress_text, style="BodyBold.TLabel", pady=(0, 12)
        )

    # feature: flow.done
    def _render_done(self) -> None:
        self._build_bottom_bar_order(
            back_cmd=self.flow.start_over,
            back_text=t("btn_start_over"),
            primary_text=t("btn_close"),
            primary_cmd=self.destroy,
            primary_enabled=True,
            extra_left=None,
        )
        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        self._add_label(body, t("done_title"), style="Title.TLabel", pady=(12, 20))
        self._add_label(body, self.flow.done_message, style="BodyBold.TLabel", pady=(0, 16))

        rep = self.flow.apply_report
        if rep is not None:
            if rep.arm_action == "restore":
                self._add_label(body, t("done_removed_line"), style="Body.TLabel", pady=(0, 12))
            elif rep.apps:
                name_map = self.flow._app_names()
                pretty = ", ".join(name_map.get(aid, aid) for aid in rep.apps)
                self._add_label(
                    body, t("done_apps_line", apps=pretty), style="Body.TLabel", pady=(0, 12)
                )

        if self.flow.eject_warning:
            self._add_label(body, self.flow.eject_warning, style="BodyBold.TLabel", pady=(8, 8))

    def _render_error(self) -> None:
        self._report_status_var.set("")
        extra = [(t("btn_save_report"), self._on_save_report)] if self.flow.can_save_report else None
        self._build_bottom_bar_order(
            back_cmd=None,
            back_text=None,
            primary_text=t("btn_try_again"),
            primary_cmd=self.flow.back,
            primary_enabled=True,
            extra_left=extra,
        )
        body = ttk.Frame(self._container)
        body.pack(fill="both", expand=True)
        self._add_label(
            body,
            self.flow.error_title or t("err_title"),
            style="Title.TLabel",
            pady=(12, 18),
        )
        self._add_label(body, self.flow.error_message, style="Body.TLabel", pady=(0, 16))

        lbl = ttk.Label(
            body,
            textvariable=self._report_status_var,
            style="BodyBold.TLabel",
            wraplength=self._current_wrap(),
        )
        lbl.pack(anchor="w", fill="x", pady=(8, 8))
        self._wrap_labels.append(lbl)

    def _on_save_report(self) -> None:
        default_path = self.flow.default_report_path()
        chosen = filedialog.asksaveasfilename(
            parent=self.root,
            title=t("btn_save_report"),
            initialdir=str(default_path.parent),
            initialfile=default_path.name,
            defaultextension=".zip",
            filetypes=[("Zip archive", "*.zip")],
        )
        if not chosen:
            return
        try:
            self.flow.save_report(chosen)
        except OSError:
            self._report_status_var.set(t("report_save_failed"))


# feature: dev.fake_drives
def run_gui(
    *,
    fake_drives_dir: Optional[Union[str, Path]] = None,
    source: Optional[Union[str, Path]] = None,
    config_dir: Optional[Union[str, Path]] = None,
) -> int:
    """Launch the Tk desktop installer window."""
    list_fn = (
        (lambda: list_fake_drives(fake_drives_dir))
        if fake_drives_dir is not None
        else None
    )
    eject_fn = (
        make_fake_eject(config_dir=config_dir)
        if fake_drives_dir is not None
        else None
    )
    flow = Flow(
        config_dir=config_dir,
        list_drives_fn=list_fn,
        eject_fn=eject_fn,
        override_source=source,
    )
    root = tk.Tk()
    G80App(root, flow)
    root.mainloop()
    return 0
