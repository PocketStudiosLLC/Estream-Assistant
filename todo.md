# To test

Everything below is built but hasn't been tried for real yet. Most of it needs the store PC.
The old store-PC test plans (docs/test2-5.txt) were removed in v0.1.12; their results are below.

## v2.2.0: new items + 12-digit stock sheet fix (store PC: docs/store-pc-new-items.txt)
- [ ] Part 1: 12-digit fix in New-EsStockSheet.ps1 (docs/store-pc-fix-12-digit.txt). Sheets 10770-10774 (Dec 2 and 9)
      still lost every 12-digit barcode (Jones sodas, spinach dip, spring mix).
- [ ] Part 2: New-EsItem.ps1 written; Set-EsItem.ps1 gets -PacksPerCase/-UnitsPerPack.
- [ ] Part 3: TEST item C 2999990000030 dry run + save, values and taxes read back.
- [ ] Part 4: TEST item D 499999000014 (12 digits) made from the Building tab, then a 12-digit stock sheet (deleted).
- [ ] Part 5: TEST item E 2999990000047 made from the chat (No first, then Yes).
- [ ] Taxes follow the category's department (owner's rule): eStream by itself, or the script sets them? (handoff6-report.txt)
- [ ] Vendor test 2b from handoff5.txt (re-add vendor 164 to TEST item A).

## With a real API key
- [ ] Settings → Test connection works.
- [ ] A chat question gets an answer, and the second message shows cache reads in the app log (not 0).
- [ ] "lays cucumber" gives numbered choices; clicking one works.
- [ ] Receipt: drop a real invoice photo. Lines, costs and unreadable lines look right.
- [ ] Receipt: "30% markup on the chips" gives sensible prices.
- [ ] Receipt: try a PDF invoice.
- [ ] Count sheet photo: counts are read and only added after you confirm.
- [ ] Model routing: a text message uses the chat model, a message with a photo/PDF uses the receipt model (check the app log).
- [ ] Is Sonnet good enough for chat, or is Haiku enough? Is the receipt model at medium effort right for receipts?
- [ ] Asking Claude to save is refused.

## Reports and stock sheets (on the store PC, Data source = Sql)
- [ ] Open the app log after starting: it says either "Stock sheet tables: columns as expected" or
      "Stock sheet tables are different…" with the real columns. If different, send that line so the sheet queries can be fixed
      (`SqlItemRepository.StockSheetColumns` and the two sheet queries).
- [ ] Reports tab → Negative stock: the count looks right next to eStream, and it comes back in a few seconds.
- [ ] Below minimum / Above re-order max / Zero stock look sensible.
- [ ] Ask the assistant "which items have negative stock?": it uses stock_report and points to the Reports tab.
- [ ] Stock sheets: the open sheets match eStream (Inventory > Stock Sheets), incl. the owner's 10749, 10750, 10754 marked protected.
- [ ] Open one sheet: item names and UPCs are right (if not, `Adjustments.Invennum` isn't the barcode), counted/system match eStream's
      Print Stock On Hand for that sheet.
- [ ] Export CSV opens in Excel; Print prints a readable table.

## On the store PC (Windows)
- [x] The installer runs without admin rights; the app starts from the Start menu.
- [ ] Data source Sql: lookups and name search work, and they're fast.
- [ ] Scanner: scans are picked up wherever the focus is in the app.
- [ ] Drag and drop, Ctrl+V paste and Add receipt… work.
- [ ] Phone photos come out the right way up.
- [ ] A file put in `C:\eStreamAutomation\Receipts` shows up in the app.
- [ ] Finish receipt moves the file to `Receipts\Done`.
- [ ] Open Power Automate Desktop button works.
- [ ] Layout at 125% and 150% display scaling.

## With the real scripts (PowerShell engine)
- [x] Copy `C:\eStreamAutomation` to the dev PC and fix the TODOs in the code (done from the Phase C hand-off, 2026-11-22).
- [x] Copy the hand-off's `eStreamUI.psm1` and every `.ps1` to `C:\eStreamAutomation` on the store PC if they aren't there yet
  (the hand-off says every script imports the new module).
- [x] Delete any old `assistant_*.csv` left in `C:\eStreamAutomation\Inbox` by earlier versions (they would be applied again
  by a plain `Invoke-EsCsv.ps1` run). The app now keeps its CSVs in its own runs folder.
- [ ] Dry run on 60410079591 (LAYS ALL DRESS 220 g) and 60410079966 (CUCMBER LAYS) passes.
- [x] One real SAVE, with the owner watching: Applied and verified (test 2, TEST items).
- [x] Stock sheet: Check, then Make stock sheet with a few counts.
- [ ] First real stock sheet POST with the owner's real counts (posting itself worked on the TEST items in test 2).
- [ ] A script timeout is handled (rows show Failed, app keeps working).
- [x] Engine calls show in the app log with exit code and time.

## Phase C features: tested on the store PC in test 2 (v0.1.6, 2026-11-23), all passed
Report: `complete/` (gitignored). Price batch import/apply, item editor SAVE, receipt → stock sheet → POST,
label queueing, the large-change stop and Claude asking before receipt_stock_sheet all worked on the TEST items.
Timings: batch import ~16 s + 9 s/line, apply ~22 s; item editor ~14 s check + ~19 s save per item.

## v0.1.7: tested in test 3 (2026-11-23)
Passed: "N for" rule, 4+ batch routing, zero-count sheet refusal, PDF receipts, Receipts folder, file picker, stock
reports (match SQL, active items), stock_report tool, Export CSV, Test connection, choice buttons, prompt cache, PAD button.
Found and fixed in v0.1.8: GM per pack wrong for the store's 3496 "1 × N" items, margin report SQL overflow, SAVE
timeout too short when eStream Server is busy, a half-made stock sheet shown as fine, Claude not knowing lists were
cleared, receipt codes that are shelf codes (Costco).

## v0.1.8: tested in test 4 (2026-11-23), all passed
GM on "1 × N" items, margin reports, Claude and the lists, SAVE timings (~18 s an item), test 3 leftovers (SAVE notes,
receipt guard, POST with the fixed Publish script's RESULT line, Invoke-EsCsv moving Inbox files, save refused, real-item
dry run), Costco shelf-code matching, negative on-hand warning, Reports → Stock sheets with protected marks.
Found and fixed in v0.1.9: numbered facts turned into buttons / lost, deleted sheet still listed, settings file not
rewritten until Save, GM note on 1 × 1 items, double full stop, 12-digit barcode warning.

## v0.1.9: still open from test 5
- [ ] Facts lists stay as text, choices still buttons ("lays cucumber").
- [ ] Sheet 10763 shows "deleted in eStream"; card GM note; 12-digit warning in the Costco stock sheet window.
- [ ] Owner: pack sizes (Coke 1 × 32, cigarettes 1 × 10, concrete 1 × 56), count sheet chat question, sheet 10761,
      TEST labels ("2 for" price on the label?), HAAGEN DAZS 5 for $9.35, CUCMBER LAYS in pending batches.
- [ ] Owner hands-on: scanner, drag and drop, phone photos, print, scaling, a real invoice.
- [x] 12-digit barcodes on stock sheets: confirmed dropped by eStream's import (issues.txt 2026-11-25, sheet 10768,
      both G.H.CRETORS items). Fix to try on the store PC: `docs/store-pc-fix-12-digit.txt`.

## v0.1.10: owner feedback
- [ ] Select and copy text in a chat message; Copy chat pastes the whole chat; mouse wheel still scrolls the chat.
- [ ] Claude's replies are short ("Scan the POPCORN 220 g barcode."), still with Now → New and the SAVE reminder.
- [ ] Owner's problem "sometimes when adding an item": get the copied chat (Copy chat) or that day's app log.

## v0.1.11: owner feedback
- [ ] Tabs in the new order; History still reloads when opened; scans still count on the Stock counts tab.
- [ ] Pending changes: Run button, and the Run/SAVE explanation under the empty-list text.
- [ ] Bugs button: a failed lookup or dry run shows up with "Bugs (n)"; Open file location selects issues.txt.
- [ ] Reports > Colors: red / yellow / green on On hand (and System/Counted on a stock sheet).

## v0.1.12: owner feedback (issues.txt 2026-11-25)
- [ ] Store PC: run `docs/store-pc-fix-12-digit.txt` (leading 0 on 12-digit barcodes in New-EsStockSheet.ps1).
      Then remove the 12-digit warning (`StockCounts.TwelveDigitWarning`) if it works.
- [ ] A wrong sheet says "Sheet N is wrong. DON'T post it. Missing: <item names>."
- [ ] Receipt replies and line warnings are short ("Line 4: scan the POPCORN 220 g barcode.").

## v0.2.0: long receipts
- [ ] Attach `Superstore 1.pdf` (or another long till roll): the tray says "read as N pictures" and Claude reads every
      line, with no item counted twice or lost at a cut.
- [ ] A phone photo of a long receipt (taller than twice its width) is cut into strips too.
- [ ] A typed (emailed) PDF invoice still goes as a PDF.
- [ ] Pictures leave the chat only after every line is on a POSTED stock sheet (the chat says so), not when the sheet
      is only made; the next message's cost in the app log drops.

## Next: Pending tab (receipts saved for later)
- [ ] Chat model: a PC set up before v0.1.4 moves from Opus to Sonnet for ordinary chat (Settings shows claude-sonnet-5-5);
      receipts still use Opus.
- [ ] Out of credit (or any API error) shows a plain sentence, no JSON.
- [ ] Read a receipt with a few rows that need you, press "Save for later": the receipt card closes, the chat says so,
      the tab says "Pending (1)", and the original leaves the Receipts folder (not offered again at startup).
- [ ] Pending tab: the receipt is beside the rows; the rows that need you are highlighted on the picture in about the
      right place (Claude's estimate), and the one being asked about is orange.
- [ ] Scan a barcode for a "Scan the barcode for row N" question: it fills in and moves to the next question.
      Quantity, units and "Yes, it's right" work; "Leave it out" and "Put back" work.
- [ ] Make stock sheet from the Pending tab (with a question still open: it asks first), post it on Stock counts, then
      the receipt says Done; Finish files it in Receipts\Done.
- [ ] Close and reopen the app: the saved receipt and its answers are still there.
- [ ] Ask Claude "what did we pay for X" about a saved or finished receipt: it answers from search_receipts without
      asking for the picture.

## Still to build after testing
- [ ] Stop after current item and "row x of N" (needs progress output from the scripts).
- [x] Publish-EsStockSheet.ps1 RESULT line + exit 1, Invoke-EsCsv.ps1 moving Inbox files (done on the store PC in
      test 3, Handoff-Test3\FIX-NOTES.txt; on-screen run in test 4).
- [ ] Zero stock report: capped at 5000 rows sorted by sold, so the top is odd items. Maybe sort or filter better.
- [ ] Import-EsPriceBatch.ps1: a clearer per-line status than "DryRunOK" for lines in a real pending batch (the app copes as it is).
- [ ] Power Automate Desktop executor (optional; needs a non-interactive flow).
- [ ] Lookups through `Get-EsItem.ps1` when SQL is down.
