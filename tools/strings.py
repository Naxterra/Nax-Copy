# Single source for src/NaxCopy/Strings/{en-US,de-DE}/Resources.resw — both languages always get the same keys.
# Run: python tools/strings.py   (then rebuild)
# Keys with a "." are x:Uid properties (XAML); the rest are read in code via LocalizationService.
# Keys ending in "One" are the singular of the key without it (LocalizationService.Plural).
import os
from xml.sax.saxutils import escape

S = {
    # ---- main window (x:Uid)
    "StartNowButton.Content": ("Start now", "Jetzt starten"),
    "CancelJobButton.Content": ("Cancel", "Abbrechen"),
    "ShowErrorsButton.Content": ("Show errors", "Fehler anzeigen"),
    "RetryButton.Content": ("Retry failed", "Fehlgeschlagene wiederholen"),
    "OpenTargetButton.Content": ("Open destination", "Ziel öffnen"),
    "RemoveJobButton.Content": ("Remove from list", "Aus Liste entfernen"),
    "RemoveJobButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip": ("Removes this job from the list. The copied files stay.", "Nimmt den Auftrag aus der Liste. Die kopierten Dateien bleiben erhalten."),
    "EmptyTitle.Text": ("No copy jobs", "Keine Kopieraufträge"),
    "ClearFinishedButton.Content": ("Clear finished from list", "Erledigte aus Liste entfernen"),
    "ClearFinishedButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip": ("Removes all finished jobs from the list. The copied files stay.", "Nimmt alle erledigten Aufträge aus der Liste. Die kopierten Dateien bleiben erhalten."),
    "SettingsButton.Content": ("Settings", "Einstellungen"),

    "NewJobButton.Content": ("New job…", "Neuer Auftrag…"),
    "EmptyNewJobButton.Content": ("New job…", "Neuer Auftrag…"),

    # ---- new job dialog (x:Uid + code)
    "NewJobDialog.Title": ("New job", "Neuer Auftrag"),
    "NewJobDialog.PrimaryButtonText": ("Start", "Starten"),
    "NewJobDialog.CloseButtonText": ("Cancel", "Abbrechen"),
    "NewJobSources.Text": ("What", "Was"),
    "NewJobSourcesEmpty.Text": ("Add files or folders, or drag them here from Explorer.", "Dateien oder Ordner hinzufügen, oder aus dem Explorer hierher ziehen."),
    "NewJobAddFiles.Content": ("Add files…", "Dateien hinzufügen…"),
    "NewJobAddFolder.Content": ("Add folder…", "Ordner hinzufügen…"),
    "NewJobRemove.Content": ("Remove from list", "Aus Liste entfernen"),
    "NewJobDestination.Text": ("Where to", "Wohin"),
    "NewJobDestinationBox.PlaceholderText": ("Destination folder, e.g. D:\\Backup", "Zielordner, z. B. D:\\Sicherung"),
    "NewJobBrowse.Content": ("Browse…", "Durchsuchen…"),
    "NewJobDestinationNotFull": ("Enter a full path, e.g. D:\\Backup.", "Bitte einen vollständigen Pfad angeben, z. B. D:\\Sicherung."),
    "NewJobDestinationIsFile": ("That is a file, not a folder.", "Das ist eine Datei, kein Ordner."),
    "NewJobDestinationNeedsAdmin": ("Windows only lets administrators write to this folder, and Nax-Copy runs without administrator rights. Copy there with Explorer, which asks for permission.",
                                    "In diesen Ordner dürfen nur Administratoren schreiben, und Nax-Copy läuft ohne Administratorrechte. Kopieren Sie dorthin mit dem Explorer, der dafür um Erlaubnis fragt."),
    "NewJobModeCopy": ("Copy", "Kopieren"),
    "NewJobModeMove": ("Move", "Verschieben"),
    "NewJobDropCaption": ("Add to job", "Zum Auftrag hinzufügen"),

    # ---- job cards (code)
    "TitleCopyCount": ("Copy {0} files ({1}) to {2}", "{0} Dateien ({1}) nach {2} kopieren"),
    "TitleCopyCountOne": ("Copy {0} file ({1}) to {2}", "{0} Datei ({1}) nach {2} kopieren"),
    "TitleMoveCount": ("Move {0} files ({1}) to {2}", "{0} Dateien ({1}) nach {2} verschieben"),
    "TitleMoveCountOne": ("Move {0} file ({1}) to {2}", "{0} Datei ({1}) nach {2} verschieben"),
    "TitleCopy": ("Copy {0} items to {1}", "{0} Elemente nach {1} kopieren"),
    "TitleCopyOne": ("Copy {0} item to {1}", "{0} Element nach {1} kopieren"),
    "TitleMove": ("Move {0} items to {1}", "{0} Elemente nach {1} verschieben"),
    "TitleMoveOne": ("Move {0} item to {1}", "{0} Element nach {1} verschieben"),
    "RetryPrefix": ("Retry: ", "Wiederholung: "),
    "Pause": ("Pause", "Pausieren"),
    "Resume": ("Resume", "Fortsetzen"),
    "StateWaiting": ("Waiting", "Wartet"),
    "StatePlanning": ("Preparing…", "Wird vorbereitet…"),
    "StateRunning": ("Running", "Läuft"),
    "StatePaused": ("Paused", "Pausiert"),
    "StateDone": ("Done", "Fertig"),
    "StateDoneWithErrors": ("Done, {0} errors", "Fertig, {0} Fehler"),
    "StateDoneWithErrorsOne": ("Done, {0} error", "Fertig, {0} Fehler"),
    "StateCancelled": ("Cancelled", "Abgebrochen"),
    "StateFailed": ("Failed", "Fehlgeschlagen"),
    "WaitingDetail": ("Waits for the job that uses the same drive. “Start now” runs both at once.",
                      "Wartet auf den Auftrag, der dasselbe Laufwerk nutzt. „Jetzt starten“ lässt beide gleichzeitig laufen."),
    "ProgressBytes": ("{0} of {1}", "{0} von {1}"),
    "ProgressFiles": ("{0} of {1} files", "{0} von {1} Dateien"),
    "ProgressFilesOne": ("{0} of {1} file", "{0} von {1} Datei"),
    "ProgressSpeed": ("{0}/s, {1} files/s", "{0}/s, {1} Dateien/s"),
    "ProgressSpeedBytes": ("{0}/s", "{0}/s"),
    "ProgressRemaining": ("{0} left", "noch {0}"),
    "ProgressErrors": ("{0} errors", "{0} Fehler"),
    "ProgressErrorsOne": ("{0} error", "{0} Fehler"),
    "DoneCopied": ("{0} copied", "{0} kopiert"),
    "DoneMoved": ("{0} moved", "{0} verschoben"),
    "DoneSkipped": ("{0} skipped", "{0} übersprungen"),
    "DoneVerified": ("{0} verified", "{0} geprüft"),
    "DoneTime": ("{0} in {1} ({2}/s)", "{0} in {1} ({2}/s)"),

    # ---- window (code)
    "EmptyIntegrationOn": ("Copy, cut, paste and drag files in Explorer as usual — Nax-Copy takes over and the job shows up here. Moves within one drive stay with Explorer, because they are instant.",
                           "Kopieren, Ausschneiden, Einfügen und Ziehen im Explorer wie gewohnt — Nax-Copy übernimmt, und der Auftrag erscheint hier. Verschieben innerhalb eines Laufwerks bleibt beim Explorer, weil es sofort geht."),
    "EmptyIntegrationOff": ("The Explorer takeover is switched off in Settings, so Explorer copies as usual.",
                            "Die Übernahme im Explorer ist in den Einstellungen ausgeschaltet; der Explorer kopiert wie gewohnt."),
    "EmptyNoIntegration": ("The Explorer integration is not installed. Reinstall Nax-Copy to have it take over copy and paste.",
                           "Die Explorer-Integration ist nicht installiert. Installieren Sie Nax-Copy neu, damit es Kopieren und Einfügen übernimmt."),
    "SummaryRunning": ("{0} running", "{0} laufen"),
    "SummaryRunningOne": ("{0} running", "{0} läuft"),
    "SummaryWaiting": ("{0} waiting", "{0} warten"),
    "SummaryWaitingOne": ("{0} waiting", "{0} wartet"),
    "SummaryFinished": ("{0} finished", "{0} erledigt"),
    "CloseRunningTitle": ("Jobs are still running", "Es laufen noch Aufträge"),
    "CloseRunningBody": ("Closing cancels them. Files already copied stay where they are; a file in progress is removed.",
                         "Beim Schließen werden sie abgebrochen. Bereits kopierte Dateien bleiben erhalten, eine halb kopierte Datei wird entfernt."),
    "CloseRunningConfirm": ("Cancel jobs and close", "Aufträge abbrechen und schließen"),
    "CloseRunningKeep": ("Keep running", "Weiterlaufen lassen"),
    "ErrorsTitle": ("{0} errors", "{0} Fehler"),
    "ErrorsTitleOne": ("{0} error", "{0} Fehler"),
    "ErrorsNeedAdmin": ("Only administrators may write to this destination, and Nax-Copy runs without administrator rights. Copy there with Explorer, which asks for permission — from now on Nax-Copy leaves such targets to Explorer by itself.",
                        "In dieses Ziel dürfen nur Administratoren schreiben, und Nax-Copy läuft ohne Administratorrechte. Kopieren Sie dorthin mit dem Explorer, der dafür um Erlaubnis fragt — solche Ziele überlässt Nax-Copy dem Explorer ab jetzt von selbst."),
    "ErrorsCopy": ("Copy list", "Liste kopieren"),
    "Close": ("Close", "Schließen"),

    # ---- conflict dialog (code)
    "ConflictTitle": ("File already exists", "Datei existiert bereits"),
    "ConflictBody": ("The destination already has a file named “{0}”.", "Im Ziel gibt es bereits eine Datei „{0}“."),
    "ConflictSource": ("New", "Neu"),
    "ConflictTarget": ("Existing", "Vorhanden"),
    "ConflictNewer": ("(newer)", "(neuer)"),
    "ConflictApplyToAll": ("Do this for all conflicts in this job", "Für alle Konflikte in diesem Auftrag"),
    "ConflictReplace": ("Replace", "Ersetzen"),
    "ConflictKeepBoth": ("Keep both", "Beide behalten"),
    "ConflictSkip": ("Skip", "Überspringen"),

    # ---- settings (x:Uid + code)
    "SettingsDialog.Title": ("Settings", "Einstellungen"),
    "SettingsDialog.PrimaryButtonText": ("Save", "Speichern"),
    "SettingsDialog.CloseButtonText": ("Cancel", "Abbrechen"),
    "SettingsIntegration.Header": ("Take over copy, paste and drag in Explorer", "Kopieren, Einfügen und Ziehen im Explorer übernehmen"),
    "SettingsIntegrationHint": ("When off, Explorer copies with its own engine again. Takes effect immediately.",
                                "Ausgeschaltet kopiert der Explorer wieder selbst. Gilt sofort."),
    "SettingsIntegrationMissing": ("The Explorer integration is not installed.", "Die Explorer-Integration ist nicht installiert."),
    "SettingsConflict.Header": ("When a file already exists", "Wenn eine Datei bereits existiert"),
    "PolicyAsk": ("Ask", "Fragen"),
    "PolicyOverwrite": ("Replace", "Ersetzen"),
    "PolicyOverwriteIfNewer": ("Replace if newer", "Ersetzen, wenn neuer"),
    "PolicySkip": ("Skip", "Überspringen"),
    "PolicyKeepBoth": ("Keep both (numbered copy)", "Beide behalten (nummerierte Kopie)"),
    "SettingsVerify.Header": ("Verify copies (reads everything twice)", "Kopien prüfen (liest alles zweimal)"),
    "SettingsVerifyHint.Text": ("Compares a checksum of each file with its copy, read back from the disk. Moves to another drive are always verified before the original is deleted.",
                                "Vergleicht eine Prüfsumme jeder Datei mit ihrer Kopie, direkt vom Datenträger gelesen. Verschieben auf ein anderes Laufwerk wird immer geprüft, bevor das Original gelöscht wird."),
    "SettingsQueue.Header": ("Jobs on the same drive run one after another", "Aufträge auf demselben Laufwerk nacheinander ausführen"),
    "SettingsClose.Header": ("Close the window when all jobs finished without errors", "Fenster schließen, wenn alle Aufträge fehlerfrei fertig sind"),
    "SettingsLanguage.Header": ("Language", "Sprache"),
    "SettingsLanguageHint.Text": ("Takes effect the next time Nax-Copy starts.", "Wird beim nächsten Start von Nax-Copy übernommen."),
}

HEADER = '''<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
'''

root = os.path.join(os.path.dirname(__file__), "..", "src", "NaxCopy", "Strings")
for index, culture in enumerate(["en-US", "de-DE"]):
    folder = os.path.join(root, culture)
    os.makedirs(folder, exist_ok=True)
    lines = [HEADER]
    for key in sorted(S):
        lines.append(f'  <data name="{escape(key)}" xml:space="preserve"><value>{escape(S[key][index])}</value></data>\n')
    lines.append("</root>\n")
    with open(os.path.join(folder, "Resources.resw"), "w", encoding="utf-8") as f:
        f.writelines(lines)
print(f"{len(S)} keys written for en-US and de-DE")
