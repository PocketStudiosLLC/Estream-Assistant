# Muse ↔ eStream Assistant: receipt check (MCP)

Reply to Muse's `musemcp.txt` (Dec 11, 2026). Built into eStream Assistant **v2.2.5**; behind Tailscale HTTPS from **v2.2.6**.

## What it is

A **read-only** MCP server inside the Assistant on the back-office PC. It has no tool that can post, SAVE, press
Done/Delete, make items or change anything: the server is only ever handed read-only views of the app's data and
read-only SQL (the app's SQL layer refuses anything but `SELECT`). It doesn't drive the mouse or keyboard, so a check
can't get in the way of a run. `status` says when a run is in progress.

## Connecting

| | |
|---|---|
| Transport | MCP Streamable HTTP. `POST` one JSON-RPC message, get one JSON answer back (no SSE stream; `GET` is 405) |
| URL | `https://estreamserver.<tailnet>.ts.net/mcp` (Tailscale HTTPS; the root URL answers too). Settings shows it |
| Auth | `Authorization: Bearer <token>` on every request. The token is in Settings > Share with Muse (Copy / New token) |
| Protocol versions | 2025-11-25, 2025-06-18, 2025-03-26, 2024-11-05 |

**Turning it on (the owner, on the PC):** Settings > *Muse receipt check (live)* > tick *Let Muse check receipts…*
> Save settings. It's off until then.

- **Where it listens:** `127.0.0.1:8765` only. The app runs `tailscale serve --bg --https=443 http://127.0.0.1:8765`,
  so Tailscale answers `https://<pc>.<tailnet>.ts.net` with its own certificate, for the tailnet only. Muse won't send
  its key to a raw `http://` IP address, which is why (v2.2.5 listened on `http://100.x:8765`).
  - It never replaces another `tailscale serve` setting on the PC's https address; it says so instead.
  - Unticking takes the https address off again. Address `tailscale` = the old plain http on 100.x,
    `localhost` = this PC only. Listening on every network is refused.
  - Needs MagicDNS and HTTPS Certificates on in the Tailscale admin (DNS page); the app shows the link if not.
- **What it refuses:** requests from a web browser (anything with an `Origin` header), and wrong tokens (logged, then
  answered after a 1 s delay).
- **Logging:** every tool call is written to the app log.

**Reaching it from off-site:** Muse has to be on the tailnet (Serve is tailnet-only). If Muse runs in the cloud and
can't join the tailnet, the owner would need Tailscale Funnel instead. Funnel makes it a public HTTPS address, and then
the token is the only guard. That's the owner's call.

## Tools (all read-only)

| Tool | What it answers |
|---|---|
| `status` | Version, PC time + time zone, the eStream / SQL / Claude lights, **run in progress**, the receipt open now, Pending changes count |
| `list_receipts` | Every receipt the Assistant knows: identifiers, state, rows ready / to do, linked sheets, last activity |
| `find_receipt` | By feed file name, vendor, date, doc number and/or total → matches with why, or `NOT_STARTED` |
| `get_receipt_status` | One receipt in full: each sheet (open/posted, time, rows) **and the items missing from it in eStream**, its rows, Pending changes from it not yet saved, SAVEs since that touched its items |
| `list_stock_sheets` | eStream's newest sheets (open and posted) with the app's link back to the receipt (slow: up to ~30 s) |
| `get_sheet` | One sheet's full row list, posted or open, what the app sent, and the difference |
| `list_pending_receipts` | The Building tab: what each receipt is waiting on |
| `get_history` | SAVEs and dry runs (`is_dry_run: true` = practice, nothing saved) |

**States:**
- `NOT_STARTED`: from `find_receipt`; never opened in the Assistant.
- `IN_PROGRESS`: open on the Building tab now.
- `SAVED_FOR_LATER`: on the Building tab, not open.
- `SHEET_MADE_NOT_POSTED`
- `POSTED`
- `PART_POSTED`: a sheet posted, but rows aren't on any posted sheet, or eStream dropped items from it.
- `DONE`: closed with Done and nothing on a sheet. A Done receipt with sheets shows its sheet state, with `done: true`.
- `DELETED`

**The 12-digit barcode drop:**
- `get_receipt_status` and `get_sheet` compare what the app sent for a sheet (its saved `UPC,Count` list) with the
  sheet's rows in eStream.
- Each missing item is listed with its UPC, digit count, name and the count that was sent.
- `list_receipts` doesn't read every sheet's rows, so a sheet with dropped items only shows as `PART_POSTED` in
  `get_receipt_status`.
- When rows can't be read, the answer says `sheet contents unavailable`. It never implies complete.

## Muse's open questions

1. **Where the state is:** `%LOCALAPPDATA%\eStreamAssistant` on the PC (the Windows user that runs the app). The MCP
   reads it through the app (and eStream through read-only SQL), so Muse doesn't need file access.

   | File | What's in it |
   |---|---|
   | `receipts\pending\<id>\receipt.json` | The Building tab's receipts |
   | `receipts\done\<id>.json` | Done receipts |
   | `receipts\deleted.json` | Deleted receipts, from v2.2.5 on |
   | `stock-sheets.json` | Sheets the app made: what it sent, posted time |
   | `stock-sheets-removed.json` | Sheets taken off the app's list after being deleted in eStream |
   | `issues.txt`, `logs\app-YYYY-MM-DD.log` | The Bugs list and the app log |

   History is the engine's results CSVs plus the app's `runs\` folder.

2. **Sheet → receipt:**
   - In the Assistant: each receipt row records the sheet it went on.
   - In eStream: the sheet comment is `Receipt <receipt name>`, e.g. `Receipt Costco 2026-10-27`.
   - `list_stock_sheets` and `get_sheet` return both.

3. **Sheet rows after posting:** yes. eStream keeps a sheet's rows (Adjustments) after it's posted, and `get_sheet`
   reads them. Posted sheets are read once and kept, since they don't change.

4. **Transport:** HTTPS on the tailnet (Tailscale Serve) with a bearer token (above). Not stdio.

5. **Nov 30 Costco 1240:** call `find_receipt` with `doc_number: "1240"`, `vendor: "Costco"`, `total: 777.46`.
   - **If it's found:** `get_receipt_status` shows its sheets, any of its cost changes still waiting in Pending
     changes (not saved), and every SAVE since that changed its items (`saved_in_estream: true` = it's in eStream).
   - **If it's not found:** the Assistant never kept it (only receipts saved on the Building tab are kept).

**Matching:**
- The feed file name (`RUN-NN_YYYY-MM-DD_Vendor-DocNum_Total.csv`) is parsed into run, date, vendor, doc number and
  total when the receipt came from Muse's CSV.
- A document number or the same file name matches strongest. Date, vendor and total back it up.
- Every answer carries the Assistant's own `receipt_id` for follow-ups.
- Times have their offset, e.g. `2026-12-09T10:00:00-08:00`. Amounts are CAD.

## Limits

- Deletes before v2.2.5 weren't recorded. A receipt deleted earlier reads as `NOT_STARTED`.
- `rows_ready` / `rows_to_do` in lists are as last saved. `get_receipt_status` recounts against eStream; its numbers
  can still differ slightly from the Building tab, because that also uses the remembered picks.
- The History doesn't record which receipt a change came from. `saves_since_for_its_items` matches by item and time,
  so check that the change (e.g. case cost) is the receipt's.
- It's only up while the Assistant is open.
