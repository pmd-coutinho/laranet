<?php
// M17 phase 2 conformance: runs Laravel 12's own password reset and email verification code and prints the results as
// JSON (recorded/passwords.json): the broker's status lines, the token a DatabaseTokenRepository makes and the row it
// stores, hash_hmac over a fixed random string, the ResetPassword and VerifyEmail links, and both mails rendered as
// MailChannel renders them (subject, HTML and text), in English and with the publishing app's lang/pt.json.
// PasswordsConformanceM17Tests compares LaraNet with it.
// Run: nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh

require __DIR__.'/vendor/autoload.php';

use Illuminate\Auth\Notifications\ResetPassword;
use Illuminate\Auth\Notifications\VerifyEmail;
use Illuminate\Auth\Passwords\DatabaseTokenRepository;
use Illuminate\Config\Repository as Config;
use Illuminate\Container\Container;
use Illuminate\Contracts\Auth\CanResetPassword;
use Illuminate\Database\Capsule\Manager as Capsule;
use Illuminate\Events\Dispatcher;
use Illuminate\Filesystem\Filesystem;
use Illuminate\Hashing\HashManager;
use Illuminate\Http\Request;
use Illuminate\Mail\Markdown;
use Illuminate\Routing\Route;
use Illuminate\Routing\RouteCollection;
use Illuminate\Routing\UrlGenerator;
use Illuminate\Support\Carbon;
use Illuminate\Support\Facades\Facade;
use Illuminate\Translation\FileLoader;
use Illuminate\Translation\Translator;
use Illuminate\View\Compilers\BladeCompiler;
use Illuminate\View\Engines\CompilerEngine;
use Illuminate\View\Engines\EngineResolver;
use Illuminate\View\Engines\FileEngine;
use Illuminate\View\Engines\PhpEngine;
use Illuminate\View\Factory;
use Illuminate\View\FileViewFinder;

const APP_KEY = 'base64:4m4rGq0e3C1kM8hxv2a1+v6hL0k9sYdQ3c7lB5n8p2w=';
const APP_URL = 'http://localhost:8080';
const APP_NAME = 'LaraNet';
const NOW = 1797415200; // 2026-12-16 10:00:00 UTC

date_default_timezone_set('UTC');
set_error_handler(function (int $level, string $message, string $file = '', int $line = 0) {
    if (in_array($level, [E_DEPRECATED, E_USER_DEPRECATED], true)) {
        return true;
    }
    throw new ErrorException($message, 0, $level, $file, $line);
});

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

// The user model: Laravel's CanResetPassword and MustVerifyEmail traits read these.
final class User implements CanResetPassword
{
    public function __construct(public int $id, public string $email)
    {
    }

    public function getKey()
    {
        return $this->id;
    }

    public function getEmailForPasswordReset()
    {
        return $this->email;
    }

    public function getEmailForVerification()
    {
        return $this->email;
    }

    public function sendPasswordResetNotification($token)
    {
    }
}

$framework = __DIR__.'/vendor/laravel/framework/src/Illuminate';
$app = new App;
Container::setInstance($app);
Facade::setFacadeApplication($app);
$app->instance('config', new Config([
    'app' => ['name' => APP_NAME, 'url' => APP_URL, 'key' => APP_KEY],
    'auth' => ['defaults' => ['passwords' => 'users'], 'passwords' => ['users' => ['expire' => 60, 'throttle' => 60]], 'verification' => ['expire' => 60]],
    'mail' => ['markdown' => ['theme' => 'default']],
]));
Carbon::setTestNow(Carbon::createFromTimestamp(NOW));

// Translator: the framework's lang/en (passwords.*) and the publishing app's lang/pt.json.
$loader = new FileLoader(new Filesystem, $framework.'/Translation/lang');
$loader->addJsonPath(realpath(__DIR__.'/../../samples/Publishing/Publishing.App/lang'));
$translator = new Translator($loader, 'en');
$translator->setFallback('en');
$app->instance('translator', $translator);

// URLs: Breeze's two routes under APP_URL, signed with APP_KEY.
$routes = new RouteCollection;
$routes->add((new Route(['GET'], 'reset-password/{token}', ['uses' => fn () => null]))->name('password.reset'));
$routes->add((new Route(['GET'], 'verify-email/{id}/{hash}', ['uses' => fn () => null]))->name('verification.verify'));
$routes->refreshNameLookups();
$urls = new UrlGenerator($routes, Request::create(APP_URL.'/'));
$urls->setKeyResolver(fn () => APP_KEY);
$app->instance('url', $urls);
$app->instance(\Illuminate\Contracts\Routing\UrlGenerator::class, $urls);

// Views: the notification e-mail and mail components, as in m18-laravel/laravel.php.
$files = new Filesystem;
$cache = sys_get_temp_dir().'/laranet-m17-blade-'.getmypid();
@mkdir($cache);
$events = new Dispatcher($app);
$resolver = new EngineResolver;
$blade = new BladeCompiler($files, $cache);
$resolver->register('blade', fn () => new CompilerEngine($blade, $files));
$resolver->register('php', fn () => new PhpEngine($files));
$resolver->register('file', fn () => new FileEngine($files));
$views = new Factory($resolver, new FileViewFinder($files, []), $events);
$views->setContainer($app);
$views->addExtension('css', 'file');
$views->addNamespace('notifications', $framework.'/Notifications/resources/views');
$views->addNamespace('mail', $framework.'/Mail/resources/views');
$app->instance('view', $views);
$app->instance(\Illuminate\Contracts\View\Factory::class, $views);
$app->instance(Factory::class, $views);
$app->instance('blade.compiler', $blade);
$app->instance(BladeCompiler::class, $blade);
foreach (['button', 'footer', 'header', 'layout', 'message', 'panel', 'subcopy', 'table'] as $component) {
    $blade->component('mail::'.$component, 'mail::'.$component);
}
$markdown = new Markdown($views, ['theme' => 'default']);

$out = ['php' => PHP_VERSION, 'laravel' => \Illuminate\Foundation\Application::VERSION, 'now' => NOW, 'year' => date('Y'), 'appUrl' => APP_URL, 'appName' => APP_NAME];

// 1. The broker's status lines (lang/en/passwords.php).
foreach (['sent', 'reset', 'throttled', 'token', 'user'] as $key) {
    $out['statuses']['passwords.'.$key] = $translator->get('passwords.'.$key, [], 'en');
}
$out['constants'] = [
    'RESET_LINK_SENT' => \Illuminate\Contracts\Auth\PasswordBroker::RESET_LINK_SENT,
    'PASSWORD_RESET' => \Illuminate\Contracts\Auth\PasswordBroker::PASSWORD_RESET,
    'INVALID_USER' => \Illuminate\Contracts\Auth\PasswordBroker::INVALID_USER,
    'INVALID_TOKEN' => \Illuminate\Contracts\Auth\PasswordBroker::INVALID_TOKEN,
    'RESET_THROTTLED' => \Illuminate\Contracts\Auth\PasswordBroker::RESET_THROTTLED,
];

// 2. Tokens: the HMAC over a fixed "random" string with the decoded APP_KEY, and a real DatabaseTokenRepository row.
$hashKey = base64_decode(substr(APP_KEY, 7));
$out['hmac'] = ['random' => 'abcdefghijklmnopqrstuvwxyz0123456789ABCD', 'token' => hash_hmac('sha256', 'abcdefghijklmnopqrstuvwxyz0123456789ABCD', $hashKey)];
$capsule = new Capsule;
$capsule->addConnection(['driver' => 'sqlite', 'database' => ':memory:']);
$connection = $capsule->getConnection();
$connection->statement('CREATE TABLE password_reset_tokens (email varchar(255) PRIMARY KEY, token varchar(255) NOT NULL, created_at datetime NULL)');
$hashing = new Container;
$hashing->instance('config', new Config(['hashing' => ['driver' => 'bcrypt', 'bcrypt' => ['rounds' => 10]]]));
$hasher = (new HashManager($hashing))->driver();
$repository = new DatabaseTokenRepository($connection, $hasher, 'password_reset_tokens', $hashKey, 3600, 60);
$user = new User(7, 'ada+reset@example.com');
$token = $repository->create($user);
$row = (array) $connection->table('password_reset_tokens')->first();
$out['repository'] = [
    'email' => $user->email,
    'token' => $token,
    'row' => $row,
    'exists' => $repository->exists($user, $token),
    'recentlyCreated' => $repository->recentlyCreatedToken($user),
];

// 3. The mails, as MailChannel renders them.
$render = function ($notification, $notifiable, string $locale) use ($app, $markdown) {
    $app->setLocale($locale);
    $message = $notification->toMail($notifiable);
    $data = $message->data();
    return [
        'subject' => $message->subject,
        'actionUrl' => $message->actionUrl,
        'introLines' => $message->introLines,
        'outroLines' => $message->outroLines,
        'html' => (string) $markdown->theme($message->theme ?: 'default')->render($message->markdown, $data),
        'text' => (string) $markdown->renderText($message->markdown, $data),
    ];
};
$out['mails'] = [];
foreach (['en', 'pt'] as $locale) {
    $out['mails']['reset.'.$locale] = $render(new ResetPassword('5f0e1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7'), new User(7, 'ada+reset@example.com'), $locale);
    $out['mails']['verify.'.$locale] = $render(new VerifyEmail, new User(7, 'ada+reset@example.com'), $locale);
}
// An address that needs encoding in both links.
$out['mails']['reset.encoded'] = $render(new ResetPassword('t/k n'), new User(42, 'José O\'Neil <jo@exämple.com>'), 'en');
$out['mails']['verify.encoded'] = $render(new VerifyEmail, new User(42, 'José O\'Neil <jo@exämple.com>'), 'en');

$app->setLocale('en');
$files->deleteDirectory($cache);
echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_THROW_ON_ERROR), "\n";
