<?php
// M18 conformance: renders every case of cases.json with Laravel 12's own mail code and prints one JSON object.
//
// - markdown:      Illuminate\Mail\Markdown::parse (league/commonmark with the table extension, unsafe links off)
// - inline:        TijsVerkoyen\CssToInlineStyles::convert (DOMDocument/libxml2, Symfony CssSelector)
// - notifications: a Illuminate\Notifications\Messages\MailMessage rendered as MailChannel renders it
//                  (Markdown::render and Markdown::renderText of notifications::email)
// - mailables:     a markdown template under views/ rendered as a Mailable renders it (Markdown::render/renderText)
// - strip_tags:    PHP's strip_tags, used by the text mail layout
//
// MailConformanceM18Tests renders the same cases with LaraNet and compares them with recorded/laravel.json.
// Regenerate with ./run-laravel.sh.
require __DIR__.'/vendor/autoload.php';

use Illuminate\Config\Repository as Config;
use Illuminate\Container\Container;
use Illuminate\Events\Dispatcher;
use Illuminate\Filesystem\Filesystem;
use Illuminate\Mail\Markdown;
use Illuminate\Notifications\Messages\MailMessage;
use Illuminate\Support\Facades\Facade;
use Illuminate\Translation\ArrayLoader;
use Illuminate\Translation\Translator;
use Illuminate\View\Compilers\BladeCompiler;
use Illuminate\View\Engines\CompilerEngine;
use Illuminate\View\Engines\EngineResolver;
use Illuminate\View\Engines\FileEngine;
use Illuminate\View\Engines\PhpEngine;
use Illuminate\View\Factory;
use Illuminate\View\FileViewFinder;
use TijsVerkoyen\CssToInlineStyles\CssToInlineStyles;

date_default_timezone_set('UTC');
set_error_handler(function (int $level, string $message, string $file = '', int $line = 0) {
    if (in_array($level, [E_DEPRECATED, E_USER_DEPRECATED], true)) {
        return true;
    }
    throw new ErrorException($message, 0, $level, $file, $line);
});

// The application: a container with the locale methods the mail layout and the translator need.
final class App extends Container
{
    public string $locale = 'en';

    public function getLocale()
    {
        return $this->locale;
    }

    public function setLocale($locale)
    {
        $this->locale = $locale;
        $this['translator']->setLocale($locale);
    }
}

// The global helpers a Laravel application gets from illuminate/foundation.
if (! function_exists('app')) {
    function app($abstract = null, array $parameters = [])
    {
        return $abstract === null ? Container::getInstance() : Container::getInstance()->make($abstract, $parameters);
    }
}
if (! function_exists('config')) {
    function config($key = null, $default = null)
    {
        return $key === null ? app('config') : app('config')->get($key, $default);
    }
}
if (! function_exists('__')) {
    function __($key = null, $replace = [], $locale = null)
    {
        return $key === null ? $key : app('translator')->get($key, $replace, $locale);
    }
}
if (! function_exists('trans')) {
    function trans($key = null, $replace = [], $locale = null)
    {
        return app('translator')->get($key, $replace, $locale);
    }
}

$cases = json_decode(file_get_contents(__DIR__.'/cases.json'), true, flags: JSON_THROW_ON_ERROR);

$app = new App;
Container::setInstance($app);
Facade::setFacadeApplication($app);
$app->instance('config', new Config([
    'app' => ['name' => $cases['app']['name'], 'url' => $cases['app']['url']],
    'mail' => ['markdown' => ['theme' => 'default']],
]));

// Translator: the JSON lines of cases.json (lang/{locale}.json in a Laravel app).
$loader = new ArrayLoader;
foreach ($cases['lang'] as $locale => $lines) {
    $loader->addMessages($locale, '*', $lines, '*');
}
$translator = new Translator($loader, 'en');
$translator->setFallback('en');
$app->instance('translator', $translator);

$files = new Filesystem;
$cache = sys_get_temp_dir().'/laranet-m18-blade-'.getmypid();
@mkdir($cache);
$events = new Dispatcher($app);
$resolver = new EngineResolver;
$blade = new BladeCompiler($files, $cache);
$resolver->register('blade', fn () => new CompilerEngine($blade, $files));
$resolver->register('php', fn () => new PhpEngine($files));
$resolver->register('file', fn () => new FileEngine($files));
$finder = new FileViewFinder($files, [__DIR__.'/views']);
$views = new Factory($resolver, $finder, $events);
$views->setContainer($app);
$views->addExtension('css', 'file');
$views->addNamespace('notifications', __DIR__.'/vendor/illuminate/notifications/resources/views');
$views->addNamespace('mail', __DIR__.'/vendor/illuminate/mail/resources/views');
$app->instance('view', $views);
$app->instance(\Illuminate\Contracts\View\Factory::class, $views);
$app->instance(Factory::class, $views);
$app->instance('blade.compiler', $blade);
$app->instance(\Illuminate\View\Compilers\BladeCompiler::class, $blade);
// The mail components as aliases of themselves: without a full Application, the tag compiler cannot guess class
// names (it asks the Application for its namespace); an alias that is not a class is rendered as the anonymous view.
foreach (['button', 'footer', 'header', 'layout', 'message', 'panel', 'subcopy', 'table'] as $component) {
    $blade->component('mail::'.$component, 'mail::'.$component);
}
$markdown = new Markdown($views, ['theme' => 'default']);
$app->instance(Markdown::class, $markdown);

$out = ['php' => PHP_VERSION, 'libxml' => LIBXML_DOTTED_VERSION, 'year' => date('Y'), 'markdown' => [], 'inline' => [], 'notifications' => [], 'mailables' => [], 'strip_tags' => []];

foreach ($cases['markdown'] as $case) {
    $out['markdown'][$case['id']] = (string) Markdown::parse($case['text']);
}

foreach ($cases['inline'] as $case) {
    try {
        $out['inline'][$case['id']] = (new CssToInlineStyles)->convert($case['html'], $case['css'] ?? null);
    } catch (Throwable $e) {
        $out['inline'][$case['id']] = ['exception' => get_class($e).': '.$e->getMessage()];
    }
}

foreach ($cases['strip_tags'] as $case) {
    $out['strip_tags'][$case['id']] = strip_tags($case['text']);
}

foreach ($cases['notifications'] as $case) {
    $app->setLocale($case['locale'] ?? 'en');
    $message = new MailMessage;
    foreach ($case['calls'] as [$method, $args]) {
        $message->{$method}(...$args);
    }
    $data = $message->data();
    $out['notifications'][$case['id']] = [
        'subject' => $message->subject,
        'html' => (string) $markdown->theme($message->theme ?: 'default')->render($message->markdown, $data),
        'text' => (string) $markdown->renderText($message->markdown, $data),
    ];
}

foreach ($cases['mailables'] as $case) {
    $app->setLocale($case['locale'] ?? 'en');
    $data = $case['data'];
    $out['mailables'][$case['id']] = [
        'html' => (string) $markdown->theme($case['theme'] ?? 'default')->render($case['view'], $data),
        'text' => (string) $markdown->renderText($case['view'], $data),
    ];
}

$app->setLocale('en');
$files->deleteDirectory($cache);
echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_THROW_ON_ERROR), "\n";
