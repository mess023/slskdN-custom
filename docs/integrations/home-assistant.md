# Home Assistant

After this guide, slskdN sends an hourly notification to your phone and PC
through Home Assistant whenever wishlist items have finished downloading.

| Device | Receives | Through |
| --- | --- | --- |
| Android phone | `message_html` (bold search text, small counts) | Home Assistant Companion app |
| Windows PC | `message_text` (plain text) | HASS.Agent |

How it works: slskdN POSTs a JSON digest to a Home Assistant **webhook**. A
Home Assistant automation with a webhook trigger forwards it to both devices.
No digest is sent in an hour without new completed wishlist downloads. All
settings and rules are in [Configuration: Home Assistant wishlist
digest](../config.md#home-assistant-wishlist-digest).

> **Not verified against current Home Assistant docs.** The Home Assistant
> details below (automation syntax, HTML support in the Companion app, push size
> limit, notifier names, webhook behaviour) were written from memory and have not
> been checked online. If something does not match your Home Assistant version,
> the Home Assistant documentation wins.

## Prerequisites

- [ ] Home Assistant reachable from slskdN over the LAN, for example
      `http://192.168.1.10:8123` or `http://homeassistant.local:8123`.
- [ ] The Companion app installed on the phone and signed in to Home Assistant.
- [ ] HASS.Agent installed on the PC, linked to Home Assistant, with
      notifications enabled in HASS.Agent.
- [ ] An administrator account in slskdN (the test button is admin only).

## Step 1: Pick a webhook id

The webhook id works like a password: anyone who can reach Home Assistant and
knows it can trigger the automation. Pick a long random string, for example
`slskdn-wishlist-digest-7f3c9a1e5b2d4c86`. You use the same id in step 3 and
step 4.

## Step 2: Find the two notifier names

| Device | Where to look | Name looks like |
| --- | --- | --- |
| Phone | Developer tools -> Actions, search for `mobile_app` | `notify.mobile_app_<device>` |
| PC | Developer tools -> Actions, search for the PC's name or `hass_agent` | the notify action the HASS.Agent integration created for the PC |

## Step 3: Add the automation

In Home Assistant, open Settings -> Automations & scenes -> Create automation ->
Edit in YAML, paste the automation below and replace the three marked values.

```yaml
alias: slskdN wishlist digest
description: Forwards the hourly slskdN wishlist digest to phone and PC.
mode: queued
triggers:
  - trigger: webhook
    # FILL IN 1: your webhook id from step 1
    webhook_id: slskdn-wishlist-digest-CHANGE-ME-TO-A-RANDOM-STRING
    allowed_methods:
      - POST
    local_only: true
actions:
  # FILL IN 2: your phone's notifier from step 2 (Companion app, HTML message)
  - action: notify.mobile_app_YOUR_PHONE
    data:
      title: "{{ trigger.json.title }}"
      message: "{{ trigger.json.message_html }}"
  # FILL IN 3: your PC's HASS.Agent notifier from step 2 (plain-text message)
  - action: notify.YOUR_HASS_AGENT_NOTIFIER
    data:
      title: "{{ trigger.json.title }}"
      message: "{{ trigger.json.message_text }}"
```

Notes:

- The syntax (`triggers:` / `trigger:` / `actions:` / `action:`) is for Home
  Assistant 2024.10 and later. Older versions use `trigger:` with
  `- platform: webhook` and `service:` instead of `action:`.
- `local_only: true` only accepts requests from the local network. slskdN must
  reach Home Assistant on the LAN, not through Nabu Casa or another
  internet-facing URL.
- `trigger.json.test` is `true` for the test notification and `false` for real
  digests, in case you want to handle them differently.

## Step 4: Configure slskdN

The webhook URL is your Home Assistant address plus `/api/webhook/` plus the id
from step 1:

```text
http://<home-assistant-host>:8123/api/webhook/<webhook id from step 1>
```

Choose one place to set it:

| Where | How |
| --- | --- |
| Web UI (form) | System -> Integrations -> Notifications -> **Home Assistant wishlist digest**: turn on **Enable hourly digest**, paste the URL, then Apply Runtime (until restart) or Save YAML (permanent). |
| Web UI (YAML) | System -> Options, add the YAML block below. |
| `slskd.yml` | Add the YAML block below. |
| Docker / environment | `SLSKD_HOME_ASSISTANT=true` and `SLSKD_HOME_ASSISTANT_WEBHOOK_URL=<url>` (see the Compose example in the next step). |

```yaml
integrations:
  home_assistant:
    enabled: true
    webhook_url: "http://192.168.1.10:8123/api/webhook/slskdn-wishlist-digest-7f3c9a1e5b2d4c86"
```

Redirects are refused. If a reverse proxy redirects `http://` to `https://`, use
the `https://` URL directly. The form blocks a URL that does not start with
`http://` or `https://`.

> **Use one place, not two.** Configure the digest either with environment
> variables or YAML, or with the Notifications form. **Save YAML** in the form
> always writes `integrations.home_assistant.enabled`, and the YAML is validated
> on its own: if the URL only lives in an environment variable or in Apply
> Runtime, the saved YAML says "enabled" without a URL and is invalid.

## Step 5: Set the time zone

Times in the message use the container's time zone. Without `TZ`, they are in
**UTC**. Add `TZ` to the slskdN service in your Docker Compose file (on TrueNAS,
in the app's Compose YAML):

```yaml
services:
  slskdn:
    pull_policy: always
    environment:
      - TZ=Europe/Amsterdam
      # Only when you configure the digest through environment variables (not the form):
      - SLSKD_HOME_ASSISTANT=true
      - SLSKD_HOME_ASSISTANT_WEBHOOK_URL=http://192.168.1.10:8123/api/webhook/<webhook id>
```

Redeploy the app afterwards. `TZ` only works if the image contains time zone
data. To check, run `ls /usr/share/zoneinfo/Europe/Amsterdam` inside the
container. If the file is missing, times stay in UTC.

## Step 6: Send a test notification

In System -> Integrations -> Notifications, press **Send test notification**. It
sends the most recently completed wishlist items right away and does not affect
the next hourly digest.

| Result | Meaning |
| --- | --- |
| Button is greyed out | No webhook URL is applied or saved yet. Apply or save it first; the test uses the applied URL, not unsaved form input. |
| "Test notification sent." and both devices show it | Done. |
| "Test notification sent." but nothing arrives | Home Assistant received it, but the automation did not deliver it. See troubleshooting. |
| "The test notification could not be sent. Check the webhook URL and whether Home Assistant is reachable." | slskdN could not reach Home Assistant or got a non-2xx answer. Check the URL, port and that no redirect is involved. |

The API itself answers `400` when no webhook URL is configured and `502` when
Home Assistant did not accept the request; the UI shows the texts above instead.

From then on, a digest arrives at the top of every hour in which at least one
wishlist item finished downloading.

## What the notification looks like

```text
slskdN: 2 wishlist items completed

Great news! The following wishlist items have completed successfully since the last update at 20-12-2026 09:00.

Example Artist Example Track
  Added: 08-11-2026 04:46 · Tries: 12
  File: Example Artist - Example Track.flac

Some Artist Some Record album
  Added: 01-12-2026 10:00 · Tries: 3
  Folder: Some Artist - Some Record (2019) [FLAC] (12 files)

Wishlist items completed: 120
Wishlist items remaining: 300
  Without search results: 280
  With results: 20
```

On the phone, the search text is bold and the last two counts are smaller.
The list stops after 10 items, or earlier when `message_html` would pass about
3 KB, and ends with `+N more` for the rest. This keeps it within the push size
limit of Firebase Cloud Messaging (about 4 KB), which Android uses when the
phone is not on the home network. Because Home Assistant renders notify
messages as templates, an opening `{` in a name is escaped so it cannot start a
template tag (`&#123;` in the HTML message, a zero-width space after `{{`, `{%`
or `{#` in the plain-text message).

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Test says sent, nothing arrives | Settings -> Automations & scenes -> the automation -> Traces. No trace: the webhook id in the URL and in the automation differ (Home Assistant answers `200` even for an unknown id). A trace with an error: a notifier name is wrong. |
| Phone gets it, PC does not | HASS.Agent notifications are off, or the HASS.Agent notifier name is wrong. |
| Phone shows tags like `<b>` as text | Your Companion app version does not render HTML. Use `message_text` for the phone action instead. |
| Times are one or two hours off | `TZ` is not set (times are UTC) or the image has no time zone data. See step 5. |
| No hourly digest | Normal when no wishlist item finished that hour. Also check that the digest is enabled, not only the URL set. Downloads you start by hand from a wishlist item's results page are not listed. |
| Test works, hourly digest fails | Check the slskdN log for `Home Assistant did not accept the wishlist digest`. The next hour retries with everything accumulated. |
