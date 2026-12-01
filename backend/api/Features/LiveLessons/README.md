# ASP.NET live lessons

The API uses ASP.NET Identity bearer tokens and the lesson's persisted teacher and student roster. For a Zoom lesson, create an ordinary lesson with `liveEnabled: true`, a UTC `startsAt` ending in `Z`, and one to five assigned students. Existing bookings default to live-disabled.

- `GET /api/lessons/{id}/live` returns the room state and permitted actions.
- `POST /api/lessons/{id}/live/start` and `/end` are teacher-only.
- `POST /api/lessons/{id}/live/join` returns uncached SDK credentials for the eligible caller. Students wait until the signed Zoom start event arrives.
- `POST /api/lessons/live/events/zoom` accepts signed Zoom lifecycle notifications and endpoint validation. The API verifies the signature and freshness before processing the request.

Apply the EF migration before starting the API with `LiveLessons__Enabled=true`. Set `LiveLessons__Zoom__SdkKey`, `LiveLessons__Zoom__SdkSecret`, `LiveLessons__Zoom__ApiKey`, and `LiveLessons__Zoom__WebhookSecret` through the deployment secret store. Grant the API key the Zoom Video SDK session-status update scope. Configure Zoom to deliver session started and ended events to the webhook. The background service closes timed-out rooms and retries provider cleanup.

Keep the pilot disabled until hosted testing verifies browser media, role access, and that a previously issued teacher or student token cannot reopen a closed Zoom room. The existing Sites portal still uses its Worker and D1 during this phase. A separate cutover will connect the portal to this API.
