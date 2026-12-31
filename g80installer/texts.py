"""All user-visible strings for the G80 Apps Installer GUI.

Every string is kept in one dict (``TEXTS``) so wording can be reviewed and
translated. Keep strings plain, short (<= 160 chars), and free of technical
jargon.
"""

from typing import Any, Dict


# feature: texts.all
TEXTS: Dict[str, str] = {
    # Window & common buttons
    "app_title": "G80 Apps",
    "btn_next": "Next",
    "btn_continue": "Continue",
    "btn_back": "Back",
    "btn_cancel": "Cancel",
    "btn_try_again": "Try again",
    "btn_save_report": "Save a report",
    "btn_start_over": "Start over",
    "btn_close": "Close",
    "btn_sources": "Sources",
    # Welcome screen
    "welcome_title": "Welcome to G80 Apps",
    "welcome_body": (
        "This puts Apple CarPlay on a 2017-2020 Genesis G80 with the 9.2-inch screen."
    ),
    "welcome_hint": (
        "You will need the map SD card from your car, or another SD card or USB stick."
    ),
    # Insert card screen
    "insert_title": "Put your card in this computer",
    "insert_body": (
        "Take the map SD card out of your car and put it into this computer or a card reader."
    ),
    "insert_waiting": "Looking for your card or USB stick...",
    "insert_found_one": "Card found. Click it to continue:",
    "insert_pick_many": "More than one drive was found. Pick the card you want to use:",
    "insert_drive_btn": "{label} ({kind}, {size})",
    "drive_kind_sd": "SD card",
    "drive_kind_usb": "USB drive",
    "insert_loading": "Reading your card and checking available apps...",
    # Card found screen
    "card_title_map": "Genesis G80 map card found",
    "card_title_apps_sd": "G80 Apps SD card found",
    "card_title_apps_usb": "G80 Apps USB stick found",
    "card_title_apps_other": "G80 Apps card or USB stick found",
    "card_title_blank_sd": "Blank SD card found",
    "card_title_blank": "USB stick or blank card found",
    "card_sw_line": "Car map software: {sw}",
    "card_sw_unknown": "Car map software: unknown",
    "card_car_installed": "In your car now: G80 Apps {ver}",
    "card_car_restored": "In your car now: original Genesis software",
    "card_car_none": "In your car now: not set up yet",
    "card_on_card_apps": "On this card now: {apps}",
    "card_on_card_none": "On this card now: no apps yet",
    "card_sd_note": (
        "This looks like an SD card without map files. CarPlay can run from it, "
        "but built-in maps won't work while this card is in the car."
    ),
    "card_usb_note": (
        "This looks like a USB stick. CarPlay won't work from a USB port "
        "(your iPhone needs it). If this is an SD card in a reader, it will work."
    ),
    "card_other_media_note": (
        "This is not a map card. CarPlay needs an SD card (your iPhone uses the "
        "USB port), and built-in maps won't work without the map card."
    ),
    "card_sw_warning": (
        "Your car's software is {sw}; this was tested on {tested}. "
        "It will most likely work. The car checks every file before it changes anything."
    ),
    "card_reinstall_note": (
        "It looks like a map update removed your apps. Continue to put them back."
    ),
    "card_interrupted_note": (
        "Your last update in the car did not finish. Continue to set the card up again."
    ),
    "card_apps_heading": "Choose the apps you want on this card:",
    "card_apps_order_hint": "Drag rows to set the order on your car, or leave them A-Z.",
    "btn_sort_az": "Reset A-Z",
    "card_app_row": "{name} (v{version}, {size})",
    "card_app_row_update": "{name} (v{old} → v{version}, {size}): update",
    "card_updates_heading": "Updates are ready for your car:",
    "card_update_line": "{name}: {old} → {new}",
    "card_update_system_name": "G80 Apps system",
    "card_updates_nudge": "Update this card, then put it in the car to get the newer versions.",
    "btn_update_card": "Update this card",
    "card_app_reason_core": "Needs system update {req}",
    "card_space_line": "Space needed: {need} of {free} free",
    "card_space_low": "Not enough room on this card. Uncheck an app or free up space.",
    "card_select_one": "Tick at least one app to continue.",
    "card_app_from": "From {source}, a third-party source",
    "card_source_failed": (
        "Could not load the apps from {name}, so they are not shown below. If you continue, any of its apps "
        "on this card are removed. To keep them, try again later."
    ),
    "card_no_apps_available": "No apps could be loaded from your sources.",
    "card_eject_after_install": "Eject after install",
    "card_block_factory": "Block this card's Genesis software update (recommended)",
    "card_block_factory_on": (
        "Your maps work as usual. The car just won't offer the Genesis update on this card, which could remove your apps."
    ),
    "card_block_factory_off": (
        "Warning: the car can offer the Genesis update on this card. Installing it could remove your apps."
    ),
    "card_link_remove": "Remove Apps from my car",
    "card_link_backup": "Back up this card first",
    "card_remove_confirm_title": "Remove Apps from your car?",
    "card_remove_confirm_body": (
        "This prepares the card to put your original Genesis screen back when you press Update."
    ),
    # Preparing screen
    "prep_title_install": "Preparing your card",
    "prep_title_remove": "Setting up removal",
    "prep_wait_note": "Please leave your card plugged in until this finishes.",
    "prep_step_download": "Downloading {name}...",
    "prep_step_check": "Checking downloaded files...",
    "prep_step_write": "Putting files on your card...",
    "prep_step_verify": "Checking every file on your card...",
    "prep_step_eject": "Safely ejecting your card...",
    "prep_busy_close": "Please wait until your card finishes before closing this window.",
    # Done screen
    "done_title": "Your card is ready",
    "done_update_needed": (
        "Start the car, wait 30 seconds, put the card in. Press OK on the update offer and follow the screen. No offer? Settings > General > SW Info/Update > Update."
    ),
    "done_no_update": "Put the card back in the car. Your apps are ready.",
    "done_factory_open": (
        "Warning: this card can also install the Genesis update. Once your apps work, do not press Update again."
    ),
    "done_apps_line": "Apps on this card: {apps}",
    "done_removed_line": "Your card is ready to bring back the original Genesis screen.",
    "done_eject_warning": (
        "Your card is ready, but could not be ejected automatically. "
        "Please eject it safely first."
    ),
    # Backup screen
    "backup_title": "Back up this card first",
    "backup_body": (
        "Make a full copy of your card on this computer before making any changes."
    ),
    "backup_folder_label": "Save backup to folder:",
    "btn_choose_folder": "Choose folder...",
    "btn_start_backup": "Start backup",
    "backup_progress": "Copied {done} of {total} files...",
    "backup_done": "Backup complete ({count} files saved).",
    "backup_err_inside_card": (
        "Please choose a folder on your computer, not inside the card itself."
    ),
    "backup_err_failed": (
        "Could not finish the backup. Check free space on your computer and try again."
    ),
    # Sources screen
    "sources_title": "App sources",
    "sources_body": "Your apps are downloaded from these trusted places:",
    "sources_default_tag": "(Default)",
    "btn_remove_source": "Remove",
    "sources_third_heading": "Third-party sources",
    "sources_third_body": (
        "More apps, made by other people. They are off until you turn them on. Nobody has reviewed their code "
        "for you: read it first, or ask someone you trust to."
    ),
    "sources_third_row": "{name} by {maintainer}: {description}",
    "sources_third_on": "On",
    "sources_third_none": "No third-party sources are listed yet.",
    "sources_third_loading": "Loading the list...",
    "sources_third_failed": "Could not load the list of third-party sources. Your own sources still work.",
    "sources_third_warning": (
        "These apps can change anything in your car, and their code has not been reviewed. "
        "Read the code first. Only turn this on if you trust who made it."
    ),
    "btn_view_code": "View code",
    "btn_turn_on": "Turn on",
    "sources_add_heading": "Add another source",
    "sources_url_hint": "Web address or folder:",
    "btn_check_source": "Check source",
    "btn_browse_folder": "Browse folder...",
    "sources_trust_warning": (
        "Apps from this source can change anything in your car. Only add sources you trust."
    ),
    "sources_key_label": "Source key ID: {key_id}",
    "sources_trust_tick": "I trust this source",
    "btn_add_source": "Add source",
    "sources_need_trust": "Please tick 'I trust this source' before adding it.",
    "sources_added_ok": "Added source: {name}",
    "sources_checking": "Checking source...",
    # Error & refusal screen
    "err_title": "Something went wrong",
    "refusal_magic_title": "This card cannot be used",
    "refusal_magic_body": (
        "This card has special workshop files on it. Please use your regular Genesis map SD "
        "card or a blank USB stick."
    ),
    "refusal_card_title": "This card cannot be prepared",
    "refusal_card_body": (
        "This card has unexpected files on it. Try another card, or save a report for help."
    ),
    "err_source_newer": "This source needs a newer version of G80 Apps.",
    "err_source_verify": "Could not verify that source. Check the address and try again.",
    "err_source_nokey": "No security key was found at that source. Check the address and try again.",
    "err_source_fetch": "Could not load the app list. Check your internet connection or Sources.",
    "err_download": "Could not download {name}. Check your internet connection and try again.",
    "err_verify": (
        "The check after copying failed. Your card may be worn out; try again or a new card."
    ),
    "err_write": (
        "Could not write to this card. Check that the lock switch is off and try again."
    ),
    "err_drive": "Could not access this card. Unplug it, plug it back in, and try again.",
    "err_generic": "Something unexpected went wrong. Try again, or save a report for help.",
    "report_saved": "Report saved to {path}",
    "report_save_failed": "Could not save the report. Please choose another folder.",
}


def t(key: str, **kwargs: Any) -> str:
    """Look up a user-visible string and format placeholders if given."""
    text = TEXTS[key]
    return text.format(**kwargs) if kwargs else text
