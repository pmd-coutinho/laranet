# Participant Brief — LaraNet ("Team Announcements")

Welcome! You are starting from a freshly generated `laranet-vue` app (already migrated and running). You may use only the public docs in `docs/guide/`.

## Goal

Build a small **Team Announcements** feature with:

1. **Model & migration**
   - `Announcement`: `Id` (long), `UserId` (long, FK to `User`), `Title` (string, max 120), `Body` (string), `PublishedAt` (DateTimeOffset?), `CreatedAt`, `UpdatedAt`.
   - Apply the migration to SQLite.
2. **Policy**
   - `AnnouncementPolicy`: any authenticated verified user can list and create announcements; only the author (`announcement.UserId == user.Id`) can delete an announcement.
3. **Routes, controller, form request, and Vue page**
   - `GET /announcements` — renders an Inertia Vue page listing announcements (newest first) with a link in the sidebar navigation.
   - `POST /announcements` — validates `title` (`required|string|max:120`) and `body` (`required|string|min:10`), creates the announcement for the signed-in user, and redirects back.
   - `DELETE /announcements/{id}` — authorizes via `AnnouncementPolicy`; non-authors receive `403`.
4. **Queued mail**
   - Creating an announcement dispatches a queued `AnnouncementPublishedMail` to the author.
5. **Feature tests** (in `tests/MyApp.Tests/`)
   - Validation rejects empty/short input.
   - Creating an announcement stores it and dispatches the queued mail (`Mail.Fake` or `Queue.Fake`).
   - A non-author attempting to delete an announcement gets `403`.

Please think aloud as you work. You do not need to finish every extra polish detail — focus on a clean working implementation and the 3 tests.
