<?php

use Illuminate\Support\Facades\Route;

// M12: this app only hosts Reverb and the golden scripts; there are no pages.
Route::get('/', fn () => 'Laravel Reverb reference app (M12)');
