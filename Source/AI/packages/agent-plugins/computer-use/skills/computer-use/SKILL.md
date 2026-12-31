---
name: computer-use
description: Operate Windows applications and games with the computer_use tool. Use for window inspection, screenshots, UI interaction, and visual verification.
---

Confirm the target machine and application. A remote session controls the remote interactive desktop. Stay on the requested machine and avoid revealing unrelated windows or sensitive information.

1. Use the native `computer_use` tool. If it is missing, search for it by name and check plugin enablement, target authorization, and session write access. Respect approval requirements and shortcut restrictions.
2. Use `{"op":"list_windows"}` to identify the window by process, title, and PID. Keep its `hwnd` for subsequent calls. Prefer background UI Automation with `get_state`, `click` by `element_index`, `set_value`, and `wait`. Refresh stale element indices.
3. For games, supply the target `hwnd` and `game:true` on every action, regardless of engine or the automatic `is_game` hint. Use `{"op":"focus","hwnd":123,"game":true}` only when authorized to take focus. Without a selector, focus requires a single recognized game window.
4. Inspect attached screenshots directly. If no image is attached, check `image_status`. Use pixels from the latest screenshot for clicks, drags, and scrolling. The tool scales them automatically. Set `coordinate_space` to `normalized` for fractions in [0, 1).
5. Foreground input takes over the target keyboard and mouse. Pass `allow_foreground:true` only with authorization. Game coordinate clicks wait for a stable frame and attach an image by default. For other windows, request `screenshot:true`. Batch only independent positions on a fixed layout with `points`. Observe the result before acting on a changed layout.
6. A stable frame indicates little visual change. A timeout returns the last frame. On `capture_failed`, take a new screenshot without repeating the input. Check `completed` after an interrupted batch. Verify unconfirmed actions with `get_state`, `wait`, or the attached image.
