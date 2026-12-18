<?php

use Illuminate\Support\Facades\Schedule;

// The M22 schedule:list corpus. The recorder freezes the clock at 2025-03-14 10:17:23 UTC.
Schedule::command('emails:send --force')->daily()->description('Send the daily emails');
Schedule::command('reports:build')->hourlyAt(30);
Schedule::command('cache:prune-stale-tags')->everyFiveMinutes();
Schedule::command('backup:run')->weeklyOn(1, '8:00')->timezone('America/New_York');
Schedule::command('invoices:close')->monthlyOn(1, '00:05')->withoutOverlapping();
Schedule::command('metrics:push')->everyThirtySeconds();
Schedule::call(fn () => null)->name('heartbeat')->everyMinute();
Schedule::command('yearly:report')->yearlyOn(6, 15, '12:00');
