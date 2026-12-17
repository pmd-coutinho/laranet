<?php

// Follow-up finding 2: how PHP's $_FILES and Laravel 12's $request->file() and validator treat file part names.
// Served by record-form-files.sh with PHP's built-in server; prints one JSON line per request.

declare(strict_types=1);

require __DIR__ . '/../vendor/autoload.php';

use Illuminate\Filesystem\Filesystem;
use Illuminate\Http\Request;
use Illuminate\Translation\FileLoader;
use Illuminate\Translation\Translator;
use Illuminate\Validation\Factory;

$request = Request::capture();
$describe = function ($file) use (&$describe) {
    if ($file === null) {
        return null;
    }
    if (is_array($file)) {
        $out = [];
        foreach ($file as $key => $value) {
            $out[] = [(string) $key, $describe($value)];
        }
        return $out;
    }
    return $file->getClientOriginalName();
};
$translator = new Translator(new FileLoader(new Filesystem(), __DIR__ . '/../vendor/laravel/framework/src/Illuminate/Translation/lang'), 'en');
$factory = new Factory($translator);
$files = $request->allFiles();
header('Content-Type: application/json');
echo json_encode([
    'photos' => $describe($request->file('photos')),
    'photosErrors' => $factory->make($files, ['photos' => 'required|array', 'photos.*' => 'image'])->errors()->toArray(),
    'avatar' => $describe($request->file('avatar')),
    'avatarErrors' => $factory->make($files, ['avatar' => 'required|file'])->errors()->toArray(),
]), "\n";
