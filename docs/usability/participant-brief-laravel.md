# Participant Brief — Laravel 12 ("Team Announcements")

Welcome! You are starting from a freshly generated Laravel 12 Vue starter kit app (already migrated and running). You may use the official Laravel 12 documentation.

## Goal

Build the exact same **Team Announcements** feature:

1. **Model & migration**
   - `Announcement`: `id`, `user_id` (FK to `users`), `title` (string, max 120), `body` (text), `published_at` (nullable timestamp), `timestamps`.
   - Apply the migration to SQLite.
2. **Policy**
   - `AnnouncementPolicy`: any authenticated verified user can list and create announcements; only the author (`$announcement->user_id === $user->id`) can delete an announcement.
3. **Routes, controller, form request, and Vue page**
   - `GET /announcements` — renders an Inertia Vue page listing announcements (newest first) with a link in the sidebar navigation.
   - `POST /announcements` — validates `title` (`required|string|max:120`) and `body` (`required|string|min:10`), creates the announcement for the signed-in user, and redirects back.
   - `DELETE /announcements/{announcement}` — authorizes via `AnnouncementPolicy`; non-authors receive `403`.
4. **Queued mail**
   - Creating an announcement dispatches a queued `AnnouncementPublishedMail` (`ShouldQueue`) to the author.
5. **Feature tests** (in `tests/Feature/`)
   - Validation rejects empty/short input.
   - Creating an announcement stores it and dispatches the queued mail (`Mail::fake()` or `Queue::fake()`).
   - A non-author attempting to delete an announcement gets `403`.

Please think aloud as you work.
