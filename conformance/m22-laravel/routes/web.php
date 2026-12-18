<?php

use App\Http\Controllers\PhotoController;
use App\Http\Controllers\ShowReport;
use App\Http\Controllers\UserController;
use Illuminate\Support\Facades\Route;

Route::get('/', [UserController::class, 'home'])->name('home');
Route::get('/health', [UserController::class, 'health']);
Route::get('/status/live', [UserController::class, 'health']);
Route::get('/users', [UserController::class, 'index'])->name('users.index');
Route::post('/users', [UserController::class, 'store'])->name('users.store');
Route::get('/users/{user}', [UserController::class, 'show'])->name('users.show')->middleware('auth');
Route::delete('/users/{user}', [UserController::class, 'destroy'])->name('users.destroy');
Route::get('/reports/{year}/{month?}', ShowReport::class)->name('reports.show');
Route::resource('photos', PhotoController::class)->only(['index', 'store', 'update']);
Route::get('/api/very/long/path/segment/that/keeps/going/and/going/{id}', [UserController::class, 'show'])->name('api.a.particularly.long.route.name.for.truncation');
Route::put('/api/items/{item}', [UserController::class, 'update']);
