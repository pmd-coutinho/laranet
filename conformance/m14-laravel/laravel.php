<?php
// M14 conformance: runs cases.json through Laravel 12's own code (illuminate/translation, illuminate/validation,
// illuminate/support Number, Carbon 3, Symfony's Request) and prints one JSON object: case id => Laravel's output.
// LocalizationConformanceM14Tests runs the same cases through LaraNet and compares with recorded/laravel.json.
// Regenerate with ./run-laravel.sh (PHP with intl, from a temporary nix shell).
require __DIR__.'/vendor/autoload.php';

use Carbon\CarbonImmutable as C;
use Illuminate\Support\Arr;
use Illuminate\Support\Number;
use Illuminate\Translation\ArrayLoader;
use Illuminate\Translation\MessageSelector;
use Illuminate\Translation\Translator;
use Illuminate\Validation\Factory;
use Symfony\Component\HttpFoundation\Request;

$cases = json_decode(file_get_contents(__DIR__.'/cases.json'), true);
$out = [];

$selector = new MessageSelector;
foreach ($cases['select'] as $i => [$line, $n, $locale]) {
    $out["select#$i"] = $selector->choose($line, $n, $locale);
}

$translator = new Translator(new ArrayLoader, 'en');
$makeReplacements = new ReflectionMethod($translator, 'makeReplacements');
foreach ($cases['replace'] as $i => [$line, $pairs]) {
    $replace = [];
    foreach ($pairs as [$name, $value]) {
        $replace[$name] = $value;
    }
    $out["replace#$i"] = $makeReplacements->invoke($translator, $line, $replace);
}

foreach ($cases['locales'] as $locale) {
    foreach ($cases['number'] as $i => $c) {
        try {
            $result = match ($c[0]) {
                'format' => Number::format($c[1], $c[2], $c[3], $locale),
                'percentage' => Number::percentage($c[1], $c[2], $c[3], $locale),
                'fileSize' => Number::withLocale($locale, fn () => Number::fileSize($c[1], $c[2], $c[3])),
                'forHumans' => Number::withLocale($locale, fn () => Number::forHumans($c[1], $c[2], $c[3])),
                'abbreviate' => Number::withLocale($locale, fn () => Number::abbreviate($c[1], $c[2], $c[3])),
                'ordinal' => Number::withLocale($locale, fn () => Number::ordinal($c[1])),
                'spell' => Number::spell($c[1], $locale),
                'spellOrdinal' => Number::withLocale($locale, fn () => Number::spellOrdinal($c[1])),
                'currency' => Number::currency($c[1], $c[2], $locale),
                'parse' => Number::parse($c[1], locale: $locale),
            };
        } catch (Throwable $e) {
            $result = 'EXC '.get_class($e);
        }
        $out["number#$locale#$i"] = $result;
    }
}

$now = C::parse($cases['dates']['now']);
C::setTestNow($now);
foreach (['en', 'pt'] as $locale) {
    foreach ($cases['dates']['values'] as $i => $value) {
        $date = C::parse($value)->locale($locale);
        $out["diff#$locale#$i"] = $date->diffForHumans();
        $out["diffshort#$locale#$i"] = $date->diffForHumans(['short' => true]);
        $out["diff2#$locale#$i"] = $date->diffForHumans(['parts' => 2]);
        $out["diffother#$locale#$i"] = $date->diffForHumans($now->addDay());
        foreach ($cases['dates']['formats'] as $j => $format) {
            $out["fmt#$locale#$i#$j"] = $date->translatedFormat($format);
        }
    }
}
C::setTestNow();

foreach ($cases['preferred'] as $i => [$header, $supported]) {
    $request = Request::create('/', 'GET', [], [], [], ['HTTP_ACCEPT_LANGUAGE' => $header]);
    $out["preferred#$i"] = $request->getPreferredLanguage($supported);
}

$loader = new ArrayLoader;
foreach ($cases['translator']['lines'] as $group => $lines) {
    $loader->addMessages('en', $group, $lines);
}
$lines = new Translator($loader, 'en');
foreach ($cases['translator']['choices'] as $i => [$key, $number, $pairs]) {
    $replace = [];
    foreach ($pairs as [$name, $value]) {
        $replace[$name] = $value;
    }
    $out["choice#$i"] = $lines->choice($key, $number, $replace);
}
foreach ($cases['translator']['gets'] as $i => $key) {
    $line = $lines->get($key);
    // A group comes back as an array; LaraNet's Get returns the key and GetGroup the lines.
    $out["get#$i"] = is_array($line) ? ['group' => count($line)] : $line;
}
foreach ($cases['translator']['has'] as $i => $key) {
    $out["has#$i"] = $lines->has($key);
}

$validationLoader = new ArrayLoader;
$validationLoader->addMessages('en', 'validation', $cases['validation']['lines']);
$validator = new Factory(new Translator($validationLoader, 'en'));
foreach ($cases['validation']['cases'] as $i => [$attribute, $value, $rules]) {
    $v = $validator->make(Arr::undot([$attribute => $value]), [$attribute => $rules]);
    $out["validation#$i"] = $v->errors()->first($attribute);
}

// Laravel's English lines, which LaraNet ships as JSON in LaraNet.Core.
foreach (['validation', 'auth', 'pagination', 'passwords'] as $group) {
    $out["framework#$group"] = require __DIR__.'/vendor/illuminate/translation/lang/en/'.$group.'.php';
}

echo json_encode($out, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_PRETTY_PRINT | JSON_PRESERVE_ZERO_FRACTION), "\n";
