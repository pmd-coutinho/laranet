<?php
// M15 conformance: runs every case of cases.json through Laravel 12's own Validator (illuminate/validation with
// the framework's English lines from illuminate/translation, egulias/email-validator, ramsey/uuid, symfony/mime,
// and a DatabasePresenceVerifier on an in-memory SQLite database seeded from cases.json) and prints one JSON object:
// case id => {passes, errors, validated} or {exception}. ValidationConformanceM15Tests runs the same cases through
// LaraNet and compares with recorded/laravel.json. Regenerate with ./run-laravel.sh.
require __DIR__.'/vendor/autoload.php';

use Illuminate\Container\Container;
use Illuminate\Database\Capsule\Manager as Capsule;
use Illuminate\Http\UploadedFile;
use Illuminate\Support\Facades\Facade;
use Illuminate\Translation\ArrayLoader;
use Illuminate\Translation\Translator;
use Illuminate\Validation\DatabasePresenceVerifier;
use Illuminate\Validation\Factory;
use Illuminate\Validation\Rule;
use Illuminate\Validation\Rules\File;
use Illuminate\Validation\Rules\Password;

date_default_timezone_set('UTC');

// As in a Laravel application (Illuminate\Foundation\Bootstrap\HandleExceptions): warnings and notices become
// ErrorException, deprecations are only logged.
set_error_handler(function (int $level, string $message, string $file = '', int $line = 0) {
    if (in_array($level, [E_DEPRECATED, E_USER_DEPRECATED], true)) {
        return true;
    }
    if (error_reporting() & $level) {
        throw new ErrorException($message, 0, $level, $file, $line);
    }

    return true;
});
ini_set('precision', '14');
ini_set('serialize_precision', '-1');

enum Status: string
{
    case Active = 'active';
    case Inactive = 'inactive';
}

enum Priority: int
{
    case Low = 1;
    case High = 2;
}

Facade::setFacadeApplication(Container::getInstance());

$corpus = json_decode(file_get_contents(__DIR__.'/cases.json'), true, 512, JSON_THROW_ON_ERROR);

// Uploaded files: written once to a temporary directory, then wrapped per case as test uploads.
$dir = sys_get_temp_dir().'/laranet-m15-'.getmypid();
@mkdir($dir);
$paths = [];
foreach ($corpus['files'] as $key => $file) {
    $path = $dir.'/'.$key.'-'.$file['name'];
    file_put_contents($path, base64_decode($file['b64']));
    $paths[$key] = $path;
}

function file_value(string $key): UploadedFile
{
    global $corpus, $paths;
    $file = $corpus['files'][$key];

    return new UploadedFile($paths[$key], $file['name'], null, ($file['failed'] ?? false) ? UPLOAD_ERR_INI_SIZE : null, true);
}

function data_value($value)
{
    if (is_array($value)) {
        if (array_key_exists('$file', $value) && count($value) === 1) {
            return file_value($value['$file']);
        }

        return array_map('data_value', $value);
    }

    return $value;
}

// The database: an in-memory SQLite connection with the corpus tables.
$capsule = new Capsule;
$capsule->addConnection(['driver' => 'sqlite', 'database' => ':memory:']);
$capsule->setAsGlobal();
$pdo = $capsule->getConnection()->getPdo();
foreach ($corpus['tables'] as $table => $spec) {
    $pdo->exec('create table "'.$table.'" ('.implode(', ', array_map(fn ($c) => '"'.$c[0].'" '.$c[1], $spec['columns'])).')');
    $insert = $pdo->prepare('insert into "'.$table.'" values ('.implode(', ', array_fill(0, count($spec['columns']), '?')).')');
    foreach ($spec['rows'] as $row) {
        $insert->execute($row);
    }
}
$verifier = new DatabasePresenceVerifier($capsule->getDatabaseManager());

function chain($target, array $calls)
{
    foreach ($calls as $call) {
        $method = array_shift($call);
        if ($method === 'dimensions') {
            $target = $target->dimensions(chain(Rule::dimensions(), $call[0]));
            continue;
        }
        $target = $target->{$method}(...$call);
    }

    return $target;
}

function rule_object(array $spec)
{
    switch ($spec['$rule']) {
        case 'in': return Rule::in($spec['values']);
        case 'notIn': return Rule::notIn($spec['values']);
        case 'contains': return Rule::contains($spec['values']);
        case 'array': return Rule::array($spec['keys']);
        case 'requiredIf': return Rule::requiredIf($spec['value']);
        case 'excludeIf': return Rule::excludeIf($spec['value']);
        case 'prohibitedIf': return Rule::prohibitedIf($spec['value']);
        case 'enum':
            $type = $spec['type'] === 'status' ? Status::class : Priority::class;
            $rule = Rule::enum($type);
            if (isset($spec['only'])) {
                $rule = $rule->only(array_map(fn ($v) => $type::from($v), $spec['only']));
            }
            if (isset($spec['except'])) {
                $rule = $rule->except(array_map(fn ($v) => $type::from($v), $spec['except']));
            }

            return $rule;
        case 'password':
            $first = $spec['chain'][0];
            $password = $first[0] === 'default' ? Password::default() : Password::min($first[1]);

            return chain($password, array_slice($spec['chain'], 1));
        case 'file':
            $start = $spec['start'];
            $file = match ($start[0]) {
                'types' => File::types($start[1]),
                'image' => File::image($start[1] ?? false),
                'default' => File::default(),
            };

            return chain($file, $spec['chain']);
        case 'dimensions': return chain(Rule::dimensions(), $spec['chain']);
        case 'date': return chain(Rule::date(), $spec['chain']);
        case 'numeric': return chain(Rule::numeric(), $spec['chain']);
        case 'email': return chain(Rule::email(), $spec['chain']);
        case 'anyOf': return Rule::anyOf($spec['rules']);
        case 'unique':
        case 'exists':
            $rule = $spec['$rule'] === 'unique' ? Rule::unique($spec['table'], $spec['column']) : Rule::exists($spec['table'], $spec['column']);
            if (array_key_exists('ignore', $spec)) {
                $rule = $rule->ignore($spec['ignore'], $spec['ignoreColumn'] ?? null);
            }
            foreach ($spec['where'] ?? [] as [$column, $value]) {
                $rule = $rule->where($column, $value);
            }
            foreach ($spec['whereNot'] ?? [] as [$column, $value]) {
                $rule = $rule->whereNot($column, $value);
            }
            foreach ($spec['whereNull'] ?? [] as $column) {
                $rule = $rule->whereNull($column);
            }
            foreach ($spec['whereNotNull'] ?? [] as $column) {
                $rule = $rule->whereNotNull($column);
            }
            foreach ($spec['whereIn'] ?? [] as [$column, $values]) {
                $rule = $rule->whereIn($column, $values);
            }
            foreach ($spec['whereNotIn'] ?? [] as [$column, $values]) {
                $rule = $rule->whereNotIn($column, $values);
            }

            return $rule;
    }
    throw new RuntimeException('Unknown rule object '.$spec['$rule']);
}

function rules(array $rules): array
{
    $out = [];
    foreach ($rules as $key => $rule) {
        $out[$key] = is_array($rule)
            ? array_map(fn ($item) => is_array($item) ? rule_object($item) : $item, $rule)
            : $rule;
    }

    return $out;
}

function normalize($value)
{
    if ($value instanceof UploadedFile) {
        return '$file:'.$value->getClientOriginalName();
    }
    if (is_array($value)) {
        return array_map('normalize', $value);
    }

    return $value;
}

$framework = require __DIR__.'/vendor/illuminate/translation/lang/en/validation.php';
$out = [];

foreach ($corpus['cases'] as $case) {
    $id = $case['id'];
    $lines = array_replace_recursive($framework, $case['lines'] ?? []);
    $loader = new ArrayLoader;
    $loader->addMessages('en', 'validation', $lines);
    $factory = new Factory(new Translator($loader, 'en'), Container::getInstance());
    $factory->setPresenceVerifier($verifier);
    // Rule objects (Password, File, Email, AnyOf) build their own validators through the Validator facade.
    Container::getInstance()->instance('validator', $factory);
    Container::getInstance()->instance('translator', $factory->getTranslator());
    if (($case['excludeUnvalidated'] ?? true) === false) {
        $factory->includeUnvalidatedArrayKeys();
    }

    try {
        $validator = $factory->make(data_value($case['data']), rules($case['rules']), $case['messages'] ?? [], $case['attributes'] ?? []);
        if ($case['stop'] ?? false) {
            $validator->stopOnFirstFailure();
        }
        $passes = $validator->passes();
        $result = ['passes' => $passes, 'errors' => $validator->errors()->messages()];
        if ($passes) {
            $result['validated'] = normalize($validator->validated());
        }
    } catch (Throwable $e) {
        $result = ['exception' => get_class($e)];
        if (getenv('M15_DEBUG')) {
            fwrite(STDERR, $id.': '.get_class($e).': '.$e->getMessage()."\n");
        }
    }
    $out[$id] = $result;
}

foreach ($paths as $path) {
    @unlink($path);
}
@rmdir($dir);

// One case per line, so a change in Laravel's answers shows as a small diff.
$flags = JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_PRESERVE_ZERO_FRACTION | JSON_INVALID_UTF8_SUBSTITUTE | JSON_THROW_ON_ERROR;
$lines = [];
foreach ($out as $id => $result) {
    $lines[] = '    '.json_encode((string) $id, $flags).': '.json_encode($result, $flags);
}
echo "{\n", implode(",\n", $lines), "\n}\n";
