---
name: fleet-skill
description: Find a Fleet recipient by name, send a message, or check how replies are returned.
---

Use FindFleetSession with the user's recipient name. With no recipient or message, list the available names and explain how to send. Do not send for a discovery request.
Use SendFleetMessage(target, message) for an explicit request to contact a session. Pass the requested name, preserve the message and its constraints, and never ask for a session ID. An @ reference supplies context only.
An exact match addresses one conversation. Another Fleet's name addresses its lead. On ambiguous or changed results ask for clarification. Never choose a partial match or substitute another recipient.
If no exact match is available and canAskLeader is true, submit the original requested name and message once. The lead handles the lookup asynchronously. Report looking_up, queued or sent as an acknowledgement only. Replies appear on the original sender's message. Do not wait, poll or resend.
