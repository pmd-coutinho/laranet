<?php

// M22 conformance: records how Laravel 12 (and the libraries it uses: vlucas/phpdotenv 5, dragonmantank/cron-expression 3,
// Symfony Console 7, Carbon 3) answers for the corpora LaraNet's tests diff against. Writes JSON to standard output.
// Run it with ./run-laravel.sh; the recording (recorded/laravel.json) is committed, so the tests need no PHP.

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Carbon\Carbon;
use Cron\CronExpression;
use Dotenv\Dotenv;
use Illuminate\Config\Repository as ConfigRepository;
use Illuminate\Console\Command;
use Illuminate\Console\OutputStyle;
use Illuminate\Console\Scheduling\Event;
use Illuminate\Console\Scheduling\EventMutex;
use Illuminate\Container\Container;
use Illuminate\Foundation\Console\RouteListCommand;
use Illuminate\Console\Scheduling\ScheduleListCommand;
use Illuminate\Foundation\Http\MaintenanceModeBypassCookie;
use Illuminate\Http\Request;
use Illuminate\Support\Env;
use Symfony\Component\Console\Input\ArgvInput;
use Symfony\Component\Console\Input\ArrayInput;
use Symfony\Component\Console\Input\InputArgument;
use Symfony\Component\Console\Input\InputDefinition;
use Symfony\Component\Console\Input\InputOption;
use Symfony\Component\Console\Output\BufferedOutput;
use Symfony\Component\Console\Output\OutputInterface;

putenv('COLUMNS=80');
putenv('LINES=50');
$result = [];

// ---------------------------------------------------------------------------------------------------------------
// 1. phpdotenv: parse and load each file through Laravel's own Env repository, then read every key with env().
// ---------------------------------------------------------------------------------------------------------------
$dotenvCases = [
    ['name' => 'basic', 'content' => "FOO=bar\nBAR=baz\nSPACED = \"with spaces\" \nNUMBER=42\n"],
    ['name' => 'quotes', 'content' => "A=\"double quoted\"\nB='single quoted'\nC=\"with \\\"escaped\\\" quotes\"\nD='a \"double\" inside'\nE=\"a 'single' inside\"\n"],
    ['name' => 'escapes', 'content' => "A=\"line1\\nline2\"\nB=\"tab\\there\"\nC='no\\nescape'\nD=\"back\\\\slash\"\nE=\"dollar \\\$HOME\"\nF=\"cr\\r ff\\f vt\\v\"\nG=unquoted\\nkept\n"],
    ['name' => 'interpolation', 'content' => "BASE=/srv\nPATH_A=\${BASE}/app\nPATH_B=\"\${BASE}/b\"\nPATH_C='\${BASE}/c'\nMISSING=\${NOPE}/x\nUNBRACED=\$BASE/y\nTWICE=\${BASE}\${BASE}\n"],
    ['name' => 'nested_interpolation', 'content' => "NAME=FOO\nFOO_VAL=one\nNESTED=\${\${NAME}_VAL}\nINNER=NAME\nDEEP=\${\${\${INNER}}_VAL}\nPARTIAL=\${\${NAME}\nMIXED=\"pre-\${\${NAME}_VAL}-post\"\n"],
    ['name' => 'multiline', 'content' => "KEY=\"first\nsecond\n  third\"\nAFTER=1\nCERT=\"-----BEGIN-----\nabc # not a comment\n-----END-----\"\nLAST=done\n"],
    ['name' => 'multiline_unterminated', 'content' => "A=1\nKEY=\"first\nsecond\n"],
    ['name' => 'comments', 'content' => "# a comment\nA=1 # trailing\nB=\"2\" # trailing\nC=3#nospace\nD='4'#x\nE=\"5 # not a comment\"\n   # indented comment\nF=six  \n#G=7\n"],
    ['name' => 'export', 'content' => "export A=1\nexport  B=\"two\"\nexportC=3\nexport\tD=4\n"],
    ['name' => 'empty', 'content' => "A=\nB=\"\"\nC=''\nD= \nE\nF=   # only a comment\n"],
    ['name' => 'special_values', 'content' => "T=true\nT2=(true)\nF=false\nF2=(false)\nN=null\nN2=(null)\nEM=empty\nEM2=(empty)\nUP=TRUE\nQD='\"quoted\"'\nQS=\"'quoted'\"\nMIX=\"'mismatch\\\"\"\nZERO=0\n"],
    ['name' => 'real_env_wins', 'externals' => ['A' => 'real', 'C' => ''], 'content' => "A=file\nB=\${A}-x\nC=from-file\n"],
    ['name' => 'duplicates', 'content' => "A=1\nA=2\nB=\${A}\nA=3\n"],
    ['name' => 'error_unterminated_quote', 'content' => "A=\"unterminated\n"],
    ['name' => 'error_unexpected_whitespace', 'content' => "A=foo bar\n"],
    ['name' => 'error_leading_equals', 'content' => "=x\n"],
    ['name' => 'error_invalid_name', 'content' => "A B=1\n"],
    ['name' => 'error_unexpected_escape', 'content' => "A=\"\\q\"\n"],
    ['name' => 'error_after_single_quote', 'content' => "A='one'two\n"],
    ['name' => 'quoted_names', 'content' => "\"QN\"=1\n'QS'=2\n"],
    ['name' => 'unicode', 'content' => "GREETING=\"héllo wörld\"\nJP=日本語\nUNAME_é=1\nREF=\${GREETING}!\n"],
    ['name' => 'crlf', 'content' => "A=1\r\nB=\"two\"\r\nC=\"multi\r\nline\"\r\n"],
    ['name' => 'dotted_names', 'content' => "APP.NAME=x\nREF=\${APP.NAME}\n"],
    ['name' => 'bom', 'content' => "\xEF\xBB\xBFA=1\nB=2\n"],
    ['name' => 'dollar_edges', 'content' => "A=\$\nB=a\$b\nC=\"\$\"\nD=\${\nE=\${A\nF=\"\${A}\"\nG='\$A'\nH=\$\$\nI=\${}\n"],
    ['name' => 'chains', 'content' => "X=1\nY=\${X}\${X}\nZ=\"\${Y}\${UNDEFINED}\${X}\"\nW=\${Z}:\${Y}\n"],
    ['name' => 'quoted_hash', 'content' => "A=\"#hash\"\nB='#hash'\nC=a#b\nD=\"a\"#b\n"],
    ['name' => 'whitespace_around', 'content' => "  A  =  1  \n\tB\t=\t\"two\"\t\n"],
];

function dotenvKeys(string $content): array
{
    preg_match_all('/^\s*(?:export\s+)?["\']?([A-Za-z0-9_.\x{80}-\x{10FFFF}]+)["\']?\s*(?:=|$)/mu', str_replace("\r", "", $content), $m);
    return array_values(array_unique($m[1]));
}

function clearEnv(array $names): void
{
    foreach ($names as $name) {
        if ($name === '') {
            continue;
        }
        putenv($name);
        unset($_ENV[$name], $_SERVER[$name]);
    }
}

$dir = sys_get_temp_dir() . '/laranet-m22-dotenv-' . getmypid();
@mkdir($dir);
$records = [];
foreach ($dotenvCases as $case) {
    $externals = $case['externals'] ?? [];
    $keys = array_values(array_unique(array_merge(dotenvKeys($case['content']), array_keys($externals))));
    clearEnv($keys);
    foreach ($externals as $k => $v) {
        putenv("$k=$v");
        $_ENV[$k] = $v;
        $_SERVER[$k] = $v;
    }
    Env::enablePutenv();
    file_put_contents("$dir/.env", $case['content']);
    $record = ['name' => $case['name'], 'content' => $case['content'], 'externals' => (object) $externals];
    try {
        $loaded = Dotenv::create(Env::getRepository(), $dir, '.env')->load();
        $record['loaded'] = (object) $loaded;
        $reads = [];
        foreach ($keys as $key) {
            $raw = Env::getRepository()->get($key);
            $value = Env::get($key, '__default__');
            $reads[$key] = ['raw' => $raw, 'type' => gettype($value), 'value' => $value];
        }
        $record['reads'] = (object) $reads;
    } catch (Throwable $e) {
        $record['error'] = get_class($e) . ': ' . $e->getMessage();
    }
    clearEnv($keys);
    $records[] = $record;
}
@unlink("$dir/.env");
@rmdir($dir);
Env::enablePutenv();
$result['dotenv'] = $records;

// env() conversions of raw repository values.
$conversions = [];
foreach (['true', 'TRUE', '(true)', 'false', '(False)', 'null', '(null)', 'NULL', 'empty', '(empty)', '"quoted"', "'single'", '"mismatch\'', '""', "''", '"', 'plain', '0', '1', ' true', 'yes'] as $raw) {
    putenv("LARANET_M22_CONV=$raw");
    $_ENV['LARANET_M22_CONV'] = $_SERVER['LARANET_M22_CONV'] = $raw;
    Env::enablePutenv();
    $value = Env::get('LARANET_M22_CONV', '__default__');
    $conversions[] = ['raw' => $raw, 'type' => gettype($value), 'value' => $value];
}
clearEnv(['LARANET_M22_CONV']);
Env::enablePutenv();
$missing = Env::get('LARANET_M22_MISSING', 'fallback');
$result['env_conversions'] = ['cases' => $conversions, 'missing_with_default' => $missing];
try {
    Env::getOrFail('LARANET_M22_MISSING');
} catch (Throwable $e) {
    $result['env_conversions']['get_or_fail_message'] = $e->getMessage();
}

// ---------------------------------------------------------------------------------------------------------------
// 2. Cron: next and previous run dates, isDue, validity (dragonmantank/cron-expression 3).
// ---------------------------------------------------------------------------------------------------------------
$expressions = [
    '* * * * *', '*/5 * * * *', '0 * * * *', '30 2 * * *', '0 2 * * *', '30 1 * * *', '0 0 1 * *', '0 0 L * *',
    '0 0 15W * *', '0 0 1W * *', '0 0 LW * *', '0 0 * * 5L', '0 0 * * 1#2', '0 0 * * 0#5', '0 9-17 * * 1-5', '0 */3 * * *',
    '15,45 * * * *', '0 0 29 2 *', '0 0 31 * *', '0 12 * JAN,JUL MON', '0 0 * * 7', '0 0 * * 0', '5-55/10 * * * *',
    '0 0 1-7 * 1', '@daily', '@hourly', '@weekly', '@monthly', '@yearly', '*/15 * * * *', '0 12 ? * SUN', '0 0 */2 * *',
    '10-20/5 3-5 * * *', '0 0 1 1,4,7,10 *', '59 23 31 12 *', '0 4 8-14 * *', '*/7 * * * *', '0 0 L 2 *', '0 22 * * 1-5',
];
$starts = ['2025-01-01 00:00:00', '2025-03-09 01:30:00', '2025-11-02 00:30:00', '2025-03-30 00:30:00', '2024-02-28 23:59:00', '2025-12-31 23:59:30', '2025-06-15 12:00:00', '2025-10-26 00:45:00'];
$zones = ['UTC', 'America/New_York', 'Europe/London', 'Australia/Lord_Howe', 'Asia/Kolkata'];
$fmt = fn (DateTimeInterface $d) => $d->format('Y-m-d\TH:i:sP');
$cron = [];
foreach ($expressions as $expression) {
    $cronExpression = new CronExpression($expression);
    foreach ($zones as $zone) {
        foreach ($starts as $start) {
            $from = new DateTimeImmutable($start, new DateTimeZone($zone));
            $entry = ['expression' => $expression, 'zone' => $zone, 'from' => $fmt($from)];
            foreach (['next0' => [0, false], 'next1' => [1, false], 'next_current' => [0, true]] as $label => [$nth, $allow]) {
                try {
                    $entry[$label] = $fmt($cronExpression->getNextRunDate($from, $nth, $allow, $zone));
                } catch (Throwable $e) {
                    $entry[$label] = 'error: ' . $e->getMessage();
                }
            }
            foreach (['prev0' => [0, false], 'prev_current' => [0, true]] as $label => [$nth, $allow]) {
                try {
                    $entry[$label] = $fmt($cronExpression->getPreviousRunDate($from, $nth, $allow, $zone));
                } catch (Throwable $e) {
                    $entry[$label] = 'error: ' . $e->getMessage();
                }
            }
            $entry['due'] = $cronExpression->isDue($from, $zone);
            $cron[] = $entry;
        }
    }
}
$validity = [];
foreach (['* * * * *', '* * * *', '* * * * * *', '60 * * * *', '* 24 * * *', '* * 0 * *', '* * 32 * *', '* * * 13 *', '* * * * 8', '*/0 * * * *', '5-1 * * * *', 'a * * * *', '@reboot', '@every', '0 0 L * *', '0 0 LW * *', '0 0 * * 1#6', '0 0 * * 1#0', '0 0 W * *', '0 0 32W * *', '0 0 * * 7L', '1,2,,3 * * * *', '0 0 ? * ?', 'JAN * * * *', '* * * JAN-MAR *', '* * * * MON-FRI', '0 0 1-31/2 * *', '0 0 * * SUN#2'] as $expression) {
    $validity[] = ['expression' => $expression, 'valid' => CronExpression::isValidExpression($expression)];
}
$result['cron'] = ['runs' => $cron, 'validity' => $validity];

// ---------------------------------------------------------------------------------------------------------------
// 3. Frequency helpers: the expression (and repeat seconds) each one leaves on a fresh event.
// ---------------------------------------------------------------------------------------------------------------
$mutex = new class implements EventMutex {
    public function create(Event $event) { return true; }
    public function exists(Event $event) { return false; }
    public function forget(Event $event) {}
};
$frequencies = [
    ['everySecond'], ['everyTwoSeconds'], ['everyFiveSeconds'], ['everyTenSeconds'], ['everyFifteenSeconds'], ['everyTwentySeconds'], ['everyThirtySeconds'],
    ['everyMinute'], ['everyTwoMinutes'], ['everyThreeMinutes'], ['everyFourMinutes'], ['everyFiveMinutes'], ['everyTenMinutes'], ['everyFifteenMinutes'], ['everyThirtyMinutes'],
    ['hourly'], ['hourlyAt', 17], ['hourlyAt', [15, 45]], ['everyOddHour'], ['everyOddHour', 10], ['everyTwoHours'], ['everyTwoHours', 15], ['everyThreeHours'], ['everyThreeHours', 5], ['everyFourHours'], ['everyFourHours', 30], ['everySixHours'], ['everySixHours', 7],
    ['daily'], ['at', '13:00'], ['dailyAt', '13:30'], ['dailyAt', '7:05'], ['dailyAt', '13'], ['twiceDaily'], ['twiceDaily', 3, 15], ['twiceDailyAt', 1, 13, 15],
    ['weekdays'], ['weekends'], ['mondays'], ['tuesdays'], ['wednesdays'], ['thursdays'], ['fridays'], ['saturdays'], ['sundays'],
    ['weekly'], ['weeklyOn', 1, '8:00'], ['weeklyOn', [1, 3], '17:45'], ['monthly'], ['monthlyOn', 4, '15:00'], ['monthlyOn'], ['twiceMonthly', 1, 16, '13:00'], ['twiceMonthly'],
    ['lastDayOfMonth', '15:00'], ['lastDayOfMonth'], ['quarterly'], ['quarterlyOn', 4, '14:00'], ['yearly'], ['yearlyOn', 6, 1, '17:00'], ['yearlyOn'], ['days', [0, 3]], ['days', 1, 2],
    ['cron', '5 4 * * sun'],
];
$frequencyRecords = [];
foreach ($frequencies as $call) {
    $method = array_shift($call);
    $event = new Event($mutex, 'cmd');
    $event->{$method}(...$call);
    $frequencyRecords[] = ['method' => $method, 'args' => $call, 'expression' => $event->getExpression(), 'repeat_seconds' => $event->repeatSeconds];
}
$chains = [
    [['weekdays'], ['hourly']], [['daily'], ['at', '10:00']], [['everyFiveMinutes'], ['weekdays']], [['hourly'], ['weekends']], [['dailyAt', '9:15'], ['mondays']],
    [['weekly'], ['at', '6:30']], [['everyTenSeconds'], ['weekdays']], [['monthlyOn', 15], ['at', '23:59']], [['twiceDaily', 9, 21], ['fridays']],
];
$chainRecords = [];
foreach ($chains as $chain) {
    $event = new Event($mutex, 'cmd');
    foreach ($chain as $call) {
        $method = array_shift($call);
        $event->{$method}(...$call);
    }
    $chainRecords[] = ['calls' => $chains[count($chainRecords)], 'expression' => $event->getExpression(), 'repeat_seconds' => $event->repeatSeconds];
}
$errors = [];
foreach ([['everyOddHour', 60], ['at', '25:00'], ['dailyAt', 'abc'], ['hourlyAt', 61]] as $call) {
    $method = array_shift($call);
    try {
        (new Event($mutex, 'cmd'))->{$method}(...$call);
        $errors[] = ['method' => $method, 'args' => $call, 'error' => null];
    } catch (Throwable $e) {
        $errors[] = ['method' => $method, 'args' => $call, 'error' => $e->getMessage()];
    }
}
$event = new Event($mutex, 'php artisan emails:send --force');
$result['frequencies'] = [
    'single' => $frequencyRecords,
    'chains' => $chainRecords,
    'errors' => $errors,
    'mutex_name' => $event->mutexName(),
    'mutex_name_hash_input' => $event->expression . 'php artisan emails:send --force',
];

// ---------------------------------------------------------------------------------------------------------------
// 4. Command signatures (Illuminate\Console\Parser) and the input they accept (Symfony ArgvInput).
// ---------------------------------------------------------------------------------------------------------------
function describeArgument(InputArgument $a): array
{
    return ['name' => $a->getName(), 'required' => $a->isRequired(), 'array' => $a->isArray(), 'default' => $a->getDefault(), 'description' => $a->getDescription()];
}

function describeOption(InputOption $o): array
{
    return [
        'name' => $o->getName(), 'shortcut' => $o->getShortcut(), 'accepts_value' => $o->acceptValue(), 'value_required' => $o->isValueRequired(),
        'value_optional' => $o->isValueOptional(), 'array' => $o->isArray(), 'default' => $o->getDefault(), 'description' => $o->getDescription(),
    ];
}

$signatures = [
    'mail:send {user}',
    'mail:send {user?}',
    'mail:send {user=foo}',
    'mail:send {user*}',
    'mail:send {user?*}',
    'mail:send {user=*a,b, c}',
    'mail:send {user} {--queue}',
    'mail:send {user} {--queue=}',
    'mail:send {user} {--queue=default}',
    'mail:send {user} {--Q|queue}',
    'mail:send {user} {--Q|queue=}',
    'mail:send {user} {--id=*}',
    'mail:send {user} {--id=*1,2}',
    'mail:send {user : The ID of the user} {--queue= : Whether the job should be queued}',
    "mail:send\n        {user : The user}\n        {--force : Force it}\n        {--Q|queue=default : The queue}",
    'mail:send {  user  } {   --queue   }',
    'mail:send',
    'mail:send {user} {extra?} {more?*}',
    'mail:send {---weird}',
    'mail:send {-x}',
    'mail:send {--a|b|c=}',
    'mail:send {--f|force} {--d|dry-run}',
    'db:seed {class? : The seeder} {--database= : The database connection to seed} {--force : Force the operation to run}',
    'route:list {--method=} {--name=} {--path=} {--except-vendor} {--json}',
    // Invalid: errors.
    '',
    '   ',
    'mail:send {user?} {other}',
    'mail:send {user*} {other?}',
    'mail:send {user} {user}',
    'mail:send {--queue} {--queue=}',
    'mail:send {--Q|queue} {--Q|quiet2}',
    'mail:send {user=}',
    'mail:send {--}',
    'mail:send {--|q}',
    'mail:send {user:desc}',
    'mail:send {user} : description outside',
    'mail:send {user {nested}}',
];
$signatureRecords = [];
foreach ($signatures as $signature) {
    $record = ['signature' => $signature];
    try {
        [$name, $arguments, $options] = Illuminate\Console\Parser::parse($signature);
        $definition = new InputDefinition();
        foreach ($arguments as $argument) {
            $definition->addArgument($argument);
        }
        foreach ($options as $option) {
            $definition->addOption($option);
        }
        $record['name'] = $name;
        $record['arguments'] = array_map('describeArgument', array_values($definition->getArguments()));
        $record['options'] = array_map('describeOption', array_values($definition->getOptions()));
    } catch (Throwable $e) {
        $record['error'] = $e->getMessage();
    }
    $signatureRecords[] = $record;
}

// Parsing argv against a command definition, as a Laravel command sees it (Symfony's "command" argument first).
$inputCases = [
    ['mail:send {user} {--queue=default}', ['42']],
    ['mail:send {user} {--queue=default}', ['42', '--queue=high']],
    ['mail:send {user} {--queue=default}', ['42', '--queue', 'high']],
    ['mail:send {user} {--queue=default}', ['42', '--queue']],
    ['mail:send {user} {--queue=default}', ['--queue', '42']],
    ['mail:send {user} {--queue=default}', ['--queue=', '42']],
    ['mail:send {user} {--queue=default}', []],
    ['mail:send {user} {--queue=default}', ['1', '2']],
    ['mail:send {user} {--queue=default}', ['42', '--unknown']],
    ['mail:send {user} {--force}', ['42', '--force']],
    ['mail:send {user} {--force}', ['42', '--force=yes']],
    ['mail:send {user} {--force}', ['42']],
    ['mail:send {user?} {--force}', []],
    ['mail:send {user=guest}', []],
    ['mail:send {users*}', ['a', 'b', 'c']],
    ['mail:send {users*}', []],
    ['mail:send {users?*}', []],
    ['mail:send {first} {rest?*}', ['a', 'b', 'c']],
    ['mail:send {user} {--id=*}', ['1', '--id=3', '--id', '4', '--id=5']],
    ['mail:send {user} {--id=*}', ['1']],
    ['mail:send {user} {--Q|queue=}', ['1', '-Q', 'high']],
    ['mail:send {user} {--Q|queue=}', ['1', '-Qhigh']],
    ['mail:send {user} {--Q|queue=}', ['1', '-Q']],
    ['mail:send {user} {--f|force} {--d|dry}', ['1', '-fd']],
    ['mail:send {user} {--f|force} {--d|dry}', ['1', '-fx']],
    ['mail:send {user} {--f|force} {--Q|queue=}', ['1', '-fQhigh']],
    ['mail:send {user}', ['--', '--not-an-option']],
    ['mail:send {user}', ['-']],
    ['mail:send {user} {--queue=}', ['1', '--queue', '-x']],
    ['mail:send {user} {--queue=}', ['1', '--queue', '']],
    ['mail:send {user}', ['']],
];
$inputRecords = [];
foreach ($inputCases as [$signature, $argv]) {
    [$name, $arguments, $options] = Illuminate\Console\Parser::parse($signature);
    $definition = new InputDefinition([new InputArgument('command', InputArgument::REQUIRED)]);
    $definition->addArguments($arguments);
    $definition->addOptions($options);
    $record = ['signature' => $signature, 'argv' => $argv];
    try {
        $input = new ArgvInput(array_merge(['artisan', $name], $argv), $definition);
        $input->validate();
        $args = $input->getArguments();
        unset($args['command']);
        $record['arguments'] = (object) $args;
        $record['options'] = (object) $input->getOptions();
    } catch (Throwable $e) {
        $record['error'] = $e->getMessage();
    }
    $inputRecords[] = $record;
}
$result['signatures'] = ['parse' => $signatureRecords, 'input' => $inputRecords];

// ---------------------------------------------------------------------------------------------------------------
// 5. Output: tables, progress bars, the classic writers, components and questions.
// ---------------------------------------------------------------------------------------------------------------
function makeCommand(?string $answers = null, int $verbosity = OutputInterface::VERBOSITY_NORMAL): array
{
    $buffer = new BufferedOutput($verbosity, false);
    $input = new ArrayInput([]);
    if ($answers !== null) {
        $stream = fopen('php://memory', 'r+');
        fwrite($stream, $answers);
        rewind($stream);
        $input->setStream($stream);
        $input->setInteractive(true);
    } else {
        $input->setInteractive(false);
    }
    $command = new class extends Command {
        protected $name = 'recorder';
        public function handle() {}
    };
    $command->setLaravel(Container::getInstance() ?? new Container());
    $style = new OutputStyle($input, $buffer);
    $command->setInput($input);
    $command->setOutput($style);
    (fn () => $this->components = new Illuminate\Console\View\Components\Factory($style))->call($command);
    return [$command, $buffer];
}

$app = new Illuminate\Foundation\Application(__DIR__);
Container::setInstance($app);
$app->instance('config', new ConfigRepository(['app' => ['timezone' => 'UTC']]));

$tables = [
    ['name' => 'basic', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'default'],
    ['name' => 'empty_rows', 'headers' => ['ID', 'Name'], 'rows' => [], 'style' => 'default'],
    ['name' => 'no_headers', 'headers' => [], 'rows' => [['a', 'b'], ['ccc', 'd']], 'style' => 'default'],
    ['name' => 'multibyte', 'headers' => ['Name', 'City'], 'rows' => [['José', 'São Paulo'], ['Zoë', 'Zürich']], 'style' => 'default'],
    ['name' => 'multiline', 'headers' => ['Key', 'Value'], 'rows' => [['one', "first\nsecond"], ['two', 'single']], 'style' => 'default'],
    ['name' => 'ragged', 'headers' => ['A', 'B', 'C'], 'rows' => [['1'], ['1', '2', '3'], ['1', '2']], 'style' => 'default'],
    ['name' => 'compact', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'compact'],
    ['name' => 'borderless', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'borderless'],
    ['name' => 'box', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'box'],
    ['name' => 'box_double', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'box-double'],
    ['name' => 'symfony_style_guide', 'headers' => ['ID', 'Name'], 'rows' => [[1, 'Taylor'], [2, 'Abigail']], 'style' => 'symfony-style-guide'],
    ['name' => 'nulls_and_bools', 'headers' => ['A', 'B'], 'rows' => [[null, ''], ['x', '0']], 'style' => 'default'],
    ['name' => 'wide_header', 'headers' => ['A very long header', 'B'], 'rows' => [['x', 'y']], 'style' => 'default'],
];
$tableRecords = [];
foreach ($tables as $table) {
    [$command, $buffer] = makeCommand();
    $command->table($table['headers'], $table['rows'], $table['style']);
    $tableRecords[] = $table + ['output' => $buffer->fetch()];
}

$progress = [];
// Every step drawn: the recorder waits longer than the bar's minimum redraw interval (1/25 s) between steps.
foreach ([['name' => 'slow_5', 'max' => 5, 'sleep' => true], ['name' => 'fast_5', 'max' => 5, 'sleep' => false], ['name' => 'slow_12', 'max' => 12, 'sleep' => true], ['name' => 'unknown_max', 'max' => 0, 'sleep' => true]] as $case) {
    [$command, $buffer] = makeCommand();
    $bar = $command->getOutput()->createProgressBar($case['max']);
    $bar->start();
    $steps = $case['max'] ?: 4;
    for ($i = 0; $i < $steps; $i++) {
        if ($case['sleep']) {
            usleep(60000);
        }
        $bar->advance();
    }
    $bar->finish();
    $progress[] = $case + ['output' => $buffer->fetch()];
}
[$command, $buffer] = makeCommand();
$command->withProgressBar(['a', 'b', 'c'], function () { usleep(60000); });
$progress[] = ['name' => 'with_progress_bar_iterable', 'max' => 3, 'sleep' => true, 'output' => $buffer->fetch()];

$writers = [];
foreach ([
    ['info', 'Information'], ['line', 'Plain line'], ['comment', 'A comment'], ['question', 'A question'], ['error', 'Something failed'],
    ['warn', 'Careful'], ['alert', 'Heads up'], ['newLine', 2],
] as [$method, $arg]) {
    [$command, $buffer] = makeCommand();
    $command->{$method}($arg);
    $writers[] = ['method' => $method, 'arg' => $arg, 'output' => $buffer->fetch()];
}
[$command, $buffer] = makeCommand(null, OutputInterface::VERBOSITY_QUIET);
$command->info('hidden when quiet');
$command->error('errors too');
$writers[] = ['method' => 'quiet', 'arg' => null, 'output' => $buffer->fetch()];

$components = [];
foreach ([
    ['info', ['Application is now in maintenance mode.']], ['error', ['Something went wrong.']], ['warn', ['Be careful.']],
    ['alert', ['Attention please']], ['twoColumnDetail', ['Environment', 'local']], ['twoColumnDetail', ['A label that is quite long indeed', 'value']],
    ['bulletList', [['first item', 'second item']]], ['success', ['It worked.']],
] as [$method, $args]) {
    [$command, $buffer] = makeCommand();
    $command->outputComponents()->{$method}(...$args);
    $components[] = ['method' => $method, 'args' => $args, 'output' => $buffer->fetch()];
}
[$command, $buffer] = makeCommand();
$command->outputComponents()->task('Caching configuration', fn () => true);
$components[] = ['method' => 'task', 'args' => ['Caching configuration', true], 'output' => preg_replace('/ \d+(\.\d+)?ms/', ' {ms}', $buffer->fetch())];
[$command, $buffer] = makeCommand();
$command->outputComponents()->task('Running a task that fails', fn () => false);
$components[] = ['method' => 'task', 'args' => ['Running a task that fails', false], 'output' => preg_replace('/ \d+(\.\d+)?ms/', ' {ms}', $buffer->fetch())];

$questions = [];
foreach ([
    ['confirm', ['Continue?', false], "y\n"], ['confirm', ['Continue?', false], "yes\n"], ['confirm', ['Continue?', false], "Y\n"],
    ['confirm', ['Continue?', false], "n\n"], ['confirm', ['Continue?', false], "\n"], ['confirm', ['Continue?', true], "\n"],
    ['confirm', ['Continue?', false], "maybe\n"], ['confirm', ['Continue?', true], "nope\n"], ['confirm', ['Continue?', false], "yep\n"],
    ['ask', ['Your name?'], "Taylor\n"], ['ask', ['Your name?', 'Guest'], "\n"], ['ask', ['Your name?', 'Guest'], "  spaced  \n"],
    ['ask', ['Your name?'], "\nAbigail\n"],
    ['choice', ['Pick one', ['red', 'green', 'blue'], 0], "1\n"], ['choice', ['Pick one', ['red', 'green', 'blue'], 0], "blue\n"],
    ['choice', ['Pick one', ['red', 'green', 'blue'], 0], "\n"], ['choice', ['Pick one', ['red', 'green', 'blue'], 'green'], "\n"],
    ['choice', ['Pick one', ['red', 'green', 'blue'], 0], "purple\n2\n"],
    ['choice', ['Pick one', ['r' => 'red', 'g' => 'green'], 'r'], "g\n"],
    ['choice', ['Pick some', ['red', 'green', 'blue'], 0, null, true], "0,2\n"],
    ['choice', ['Pick some', ['red', 'green', 'blue'], 0, null, true], "red, blue\n"],
    ['choice', ['Pick one', ['red', 'green', 'blue'], 0, 1], "purple\n"],
] as [$method, $args, $answers]) {
    [$command, $buffer] = makeCommand($answers);
    $record = ['method' => $method, 'args' => $args, 'answers' => $answers];
    try {
        $record['value'] = $command->{$method}(...$args);
    } catch (Throwable $e) {
        $record['error'] = $e->getMessage();
    }
    $record['output'] = $buffer->fetch();
    $questions[] = $record;
}
foreach ([['confirm', ['Continue?', true]], ['confirm', ['Continue?', false]], ['ask', ['Name?', 'Guest']], ['ask', ['Name?']], ['choice', ['Pick', ['a', 'b'], 1]]] as [$method, $args]) {
    [$command, $buffer] = makeCommand();
    $questions[] = ['method' => $method, 'args' => $args, 'answers' => null, 'value' => $command->{$method}(...$args), 'output' => $buffer->fetch()];
}
$result['output'] = ['tables' => $tableRecords, 'progress' => $progress, 'writers' => $writers, 'components' => $components, 'questions' => $questions];

// ---------------------------------------------------------------------------------------------------------------
// 6. The config repository.
// ---------------------------------------------------------------------------------------------------------------
$config = new ConfigRepository([
    'app' => ['name' => 'Laravel', 'debug' => false, 'port' => 8080, 'ratio' => 0.5, 'providers' => ['A', 'B'], 'nested' => ['deep' => ['value' => 'x']], 'empty' => null],
    'cache' => ['default' => 'file'],
    'dotted.key' => 'literal',
]);
$ops = [];
$record = function (string $op, $fn) use (&$ops) {
    try {
        $ops[] = ['op' => $op, 'value' => $fn()];
    } catch (Throwable $e) {
        $ops[] = ['op' => $op, 'error' => $e->getMessage()];
    }
};
$record('get app.name', fn () => $config->get('app.name'));
$record('get app.nested.deep.value', fn () => $config->get('app.nested.deep.value'));
$record('get app.nested', fn () => $config->get('app.nested'));
$record('get app.missing default', fn () => $config->get('app.missing', 'fallback'));
$record('get app.empty default', fn () => $config->get('app.empty', 'fallback'));
$record('get app.name.deeper', fn () => $config->get('app.name.deeper', 'fallback'));
$record('get dotted.key', fn () => $config->get('dotted.key'));
$record('get app.providers.1', fn () => $config->get('app.providers.1'));
$record('has app.name', fn () => $config->has('app.name'));
$record('has app.empty', fn () => $config->has('app.empty'));
$record('has app.missing', fn () => $config->has('app.missing'));
$record('getMany', fn () => $config->get(['app.name', 'app.missing' => 'dflt']));
$record('string app.name', fn () => $config->string('app.name'));
$record('string app.port', fn () => $config->string('app.port'));
$record('integer app.port', fn () => $config->integer('app.port'));
$record('integer app.name', fn () => $config->integer('app.name'));
$record('float app.ratio', fn () => $config->float('app.ratio'));
$record('float app.port', fn () => $config->float('app.port'));
$record('boolean app.debug', fn () => $config->boolean('app.debug'));
$record('boolean app.port', fn () => $config->boolean('app.port'));
$record('array app.providers', fn () => $config->array('app.providers'));
$record('array app.name', fn () => $config->array('app.name'));
$record('string missing default', fn () => $config->string('app.missing', 'd'));
$record('integer null', fn () => $config->integer('app.empty'));
$record('set app.name', function () use ($config) { $config->set('app.name', 'Renamed'); return $config->get('app.name'); });
$record('set new.deep.key', function () use ($config) { $config->set('new.deep.key', 1); return $config->get('new'); });
$record('set over scalar', function () use ($config) { $config->set('app.name.sub', 'x'); return $config->get('app.name'); });
$record('set many', function () use ($config) { $config->set(['a.b' => 1, 'c' => 2]); return [$config->get('a'), $config->get('c')]; });
$record('prepend', function () use ($config) { $config->prepend('app.providers', 'Z'); return $config->get('app.providers'); });
$record('push', function () use ($config) { $config->push('app.providers', 'Y'); return $config->get('app.providers'); });
$record('push missing', function () use ($config) { $config->push('fresh.list', 'one'); return $config->get('fresh.list'); });
$record('all', fn () => $config->all());
$result['config'] = $ops;

// ---------------------------------------------------------------------------------------------------------------
// 7. Carbon's diffForHumans, which schedule:list prints.
// ---------------------------------------------------------------------------------------------------------------
Carbon::setTestNow(Carbon::parse('2025-03-14 10:17:23', 'UTC'));
$diffs = [];
foreach ([1, 2, 30, 59, 60, 61, 89, 90, 119, 120, 600, 3540, 3599, 3600, 3601, 5400, 7199, 7200, 82800, 86399, 86400, 129600, 172800, 518400, 604800, 1209600, 2419200, 2592000, 2678400, 5270400, 31536000, 31622400, 63072000, -1, -60, -3600, -86400, 0] as $seconds) {
    $diffs[] = ['seconds' => $seconds, 'human' => Carbon::now()->addSeconds($seconds)->diffForHumans()];
}
$result['diff_for_humans'] = ['now' => '2025-03-14T10:17:23+00:00', 'cases' => $diffs];
Carbon::setTestNow();

// ---------------------------------------------------------------------------------------------------------------
// 8. A real application (bootstrap/app.php): route:list, schedule:list, down/up and key:generate.
// ---------------------------------------------------------------------------------------------------------------
function freshApp(): Illuminate\Foundation\Application
{
    $app = require __DIR__ . '/bootstrap/app.php';
    $app->make(Illuminate\Contracts\Console\Kernel::class)->bootstrap();
    return $app;
}

function artisan(Illuminate\Foundation\Application $app, string $command, array $parameters = []): array
{
    $kernel = $app->make(Illuminate\Contracts\Console\Kernel::class);
    $buffer = new BufferedOutput(OutputInterface::VERBOSITY_NORMAL, false);
    if (! empty($parameters['-v'])) {
        unset($parameters['-v']);
        $buffer->setVerbosity(OutputInterface::VERBOSITY_VERBOSE);
    }
    $code = $kernel->call($command, $parameters, $buffer);
    return ['parameters' => (object) $parameters, 'exit_code' => $code, 'output' => $buffer->fetch()];
}

@unlink(__DIR__ . '/.env');
putenv('APP_KEY=base64:' . base64_encode(str_repeat('k', 32)));
putenv('APP_ENV=local');
putenv('APP_URL=http://localhost');
putenv('CACHE_STORE=array');
putenv('SESSION_DRIVER=array');
putenv('LOG_CHANNEL=stderr');
RouteListCommand::resolveTerminalWidthUsing(fn () => 120);
ScheduleListCommand::resolveTerminalWidthUsing(fn () => 120);

$app = freshApp();
$routeList = [];
foreach ([[], ['-v' => true], ['--method' => 'get'], ['--name' => 'users'], ['--path' => 'photos'], ['--except-path' => 'api,photos'], ['--except-vendor' => true], ['--json' => true], ['--sort' => 'name'], ['--reverse' => true], ['--action' => 'PhotoController'], ['--name' => 'nothing-matches']] as $parameters) {
    $routeList[] = artisan($app, 'route:list', $parameters);
}
$result['route_list'] = ['width' => 120, 'runs' => $routeList];

Carbon::setTestNow(Carbon::parse('2025-03-14 10:17:23', 'UTC'));
$app = freshApp();
$scheduleList = [];
foreach ([[], ['-v' => true], ['--next' => true], ['--timezone' => 'America/New_York'], ['--json' => true]] as $parameters) {
    $scheduleList[] = artisan($app, 'schedule:list', $parameters);
}
$result['schedule_list'] = ['width' => 120, 'now' => '2025-03-14T10:17:23+00:00', 'runs' => $scheduleList];
Carbon::setTestNow();

// Maintenance mode: the down file, the responses and the bypass cookie.
function http(Illuminate\Foundation\Application $app, string $uri, array $headers = [], array $cookies = []): array
{
    $kernel = $app->make(Illuminate\Contracts\Http\Kernel::class);
    $server = [];
    foreach ($headers as $name => $value) {
        $server['HTTP_' . strtoupper(str_replace('-', '_', $name))] = $value;
    }
    $request = Request::create($uri, 'GET', [], $cookies, [], $server);
    $response = $kernel->handle($request);
    $cookieHeaders = [];
    foreach ($response->headers->getCookies() as $cookie) {
        $cookieHeaders[] = ['name' => $cookie->getName(), 'path' => $cookie->getPath(), 'expires_in' => $cookie->getExpiresTime() - time(), 'http_only' => $cookie->isHttpOnly(), 'same_site' => $cookie->getSameSite()];
        $GLOBALS['lastCookieValue'] = $cookie->getValue();
    }
    $out = [
        'uri' => $uri,
        'status' => $response->getStatusCode(),
        'retry_after' => $response->headers->get('Retry-After'),
        'refresh' => $response->headers->get('Refresh'),
        'location' => $response->headers->get('Location'),
        'content_type' => $response->headers->get('Content-Type'),
        'cookies' => array_values(array_filter($cookieHeaders, fn ($c) => $c['name'] === 'laravel_maintenance')),
        'body' => $response->getStatusCode() >= 500 && str_contains((string) $response->headers->get('Content-Type'), 'html') ? null : $response->getContent(),
        'body_mentions_service_unavailable' => str_contains((string) $response->getContent(), 'Service Unavailable'),
    ];
    $kernel->terminate($request, $response);
    return $out;
}

$app = freshApp();
$downFile = __DIR__ . '/storage/framework/down';
@unlink($downFile);
$maintenance = [];
$maintenance['up_when_up'] = artisan($app, 'up');
$maintenance['down_plain'] = artisan($app, 'down');
$maintenance['down_plain_file'] = json_decode(file_get_contents($downFile), true);
$maintenance['down_again'] = artisan($app, 'down');
$maintenance['plain_requests'] = [http($app, '/users'), http($app, '/users', ['Accept' => 'application/json']), http($app, '/health'), http($app, '/status/live')];
$maintenance['up'] = artisan($app, 'up');
$maintenance['up_again'] = artisan($app, 'up');
$maintenance['down_options'] = artisan($app, 'down', ['--secret' => 'let-me-in', '--retry' => 60, '--refresh' => 15, '--status' => 502]);
$maintenance['down_options_file'] = json_decode(file_get_contents($downFile), true);
$bypass = http($app, '/let-me-in');
$cookie = $GLOBALS['lastCookieValue'] ?? '';
$maintenance['option_requests'] = [
    http($app, '/users'),
    $bypass,
    http($app, '/users', [], ['laravel_maintenance' => $cookie]),
    http($app, '/users', [], ['laravel_maintenance' => base64_encode(json_encode(['expires_at' => time() + 3600, 'mac' => 'forged']))]),
    http($app, '/users', [], ['laravel_maintenance' => base64_encode(json_encode(['expires_at' => time() - 10, 'mac' => hash_hmac('sha256', (string) (time() - 10), 'let-me-in')]))]),
    http($app, '/users', [], ['laravel_maintenance' => 'not base64 json']),
    http($app, '/let-me-in/extra'),
];
$decoded = json_decode(base64_decode($cookie), true);
$maintenance['bypass_cookie'] = [
    'keys' => array_keys($decoded ?? []),
    'mac_matches' => isset($decoded['expires_at']) && hash_equals(hash_hmac('sha256', (string) $decoded['expires_at'], 'let-me-in'), $decoded['mac']),
    'valid' => MaintenanceModeBypassCookie::isValid($cookie, 'let-me-in'),
    'valid_with_other_secret' => MaintenanceModeBypassCookie::isValid($cookie, 'other'),
];
artisan($app, 'up');
$maintenance['down_redirect'] = artisan($app, 'down', ['--redirect' => '/health']);
$maintenance['down_redirect_file'] = json_decode(file_get_contents($downFile), true);
$maintenance['redirect_requests'] = [http($app, '/users'), http($app, '/health'), http($app, '/')];
artisan($app, 'up');
$maintenance['down_with_secret'] = artisan($app, 'down', ['--with-secret' => true]);
$file = json_decode(file_get_contents($downFile), true);
$maintenance['down_with_secret_secret_length'] = strlen($file['secret'] ?? '');
$maintenance['down_with_secret_output_redacted'] = str_replace($file['secret'] ?? '-', '{secret}', $maintenance['down_with_secret']['output']);
unset($maintenance['down_with_secret']);
artisan($app, 'up');
$maintenance['down_retry_date'] = artisan($app, 'down', ['--retry' => '2030-01-01 00:00:00']);
$maintenance['down_retry_date_file'] = json_decode(file_get_contents($downFile), true);
$maintenance['retry_date_request'] = http($app, '/users');
artisan($app, 'up');
@unlink($downFile);
$result['maintenance'] = $maintenance;

// key:generate against an .env file.
file_put_contents(__DIR__ . '/.env', "APP_NAME=Recorder\nAPP_KEY=\nAPP_DEBUG=true\n");
clearEnv(['APP_KEY']);
Env::enablePutenv();
$app = freshApp();
$keys = [];
$keys['generate'] = artisan($app, 'key:generate');
$env = file_get_contents(__DIR__ . '/.env');
$keys['env_shape'] = preg_replace('/^APP_KEY=base64:[A-Za-z0-9+\/]{43}=$/m', 'APP_KEY=base64:{key}', $env);
$show = artisan($app, 'key:generate', ['--show' => true]);
$keys['show_shape'] = preg_replace('/base64:[A-Za-z0-9+\/]{43}=/', 'base64:{key}', $show['output']);
$keys['env_unchanged_by_show'] = file_get_contents(__DIR__ . '/.env') === $env;
file_put_contents(__DIR__ . '/.env', "APP_NAME=Recorder\nAPP_DEBUG=true\n");
clearEnv(['APP_KEY', 'APP_NAME', 'APP_DEBUG']);
Env::enablePutenv();
$app = freshApp();
$keys['no_app_key_line'] = artisan($app, 'key:generate');
@unlink(__DIR__ . '/.env');
$result['key_generate'] = $keys;

// ---------------------------------------------------------------------------------------------------------------
// Env::writeVariables: the file after each call (or the error), from a scratch file that is deleted afterwards.
// ---------------------------------------------------------------------------------------------------------------
$writes = [];
$writeCases = [
    ['name' => 'append without a prefix group', 'initial' => "APP_NAME=x\n", 'variables' => ['FOO' => 'bar'], 'overwrite' => false],
    ['name' => 'insert after its prefix group', 'initial' => "APP_NAME=x\nDB_HOST=a\n\nMAIL_X=1\n", 'variables' => ['DB_PORT' => '5432'], 'overwrite' => false],
    ['name' => 'existing line kept without overwrite', 'initial' => "FOO=old\nBAR=1\n", 'variables' => ['FOO' => 'new'], 'overwrite' => false],
    ['name' => 'existing line replaced with overwrite', 'initial' => "FOO=old\nBAR=1\n", 'variables' => ['FOO' => 'new'], 'overwrite' => true],
    ['name' => 'empty line filled', 'initial' => "FOO=\nBAR=1\n", 'variables' => ['FOO' => 'set'], 'overwrite' => false],
    ['name' => 'identical quoted line left alone', 'initial' => "FOO=\"a b\"\n", 'variables' => ['FOO' => 'a b'], 'overwrite' => true],
    ['name' => 'quoted values', 'initial' => "", 'variables' => ['SPACE' => 'hello world', 'QUOTES' => "it's \"q\"", 'DOLLAR' => 'a$b', 'SLASH' => 'back\\slash', 'DASH' => 'a-b'], 'overwrite' => false],
    ['name' => 'empty value', 'initial' => "APP_NAME=x", 'variables' => ['APP_EMPTY' => ''], 'overwrite' => false],
    ['name' => 'no trailing newline', 'initial' => "APP_NAME=x\nAPP_ENV=local", 'variables' => ['APP_DEBUG' => 'true', 'OTHER' => 'y'], 'overwrite' => false],
    ['name' => 'missing file', 'initial' => null, 'variables' => ['FOO' => 'bar'], 'overwrite' => false],
];
foreach ($writeCases as $case) {
    $path = __DIR__ . '/storage/env-write-case';
    @unlink($path);
    if ($case['initial'] !== null) {
        file_put_contents($path, $case['initial']);
    }
    try {
        Env::writeVariables($case['variables'], $path, $case['overwrite']);
        $writes[] = $case + ['result' => file_get_contents($path), 'error' => null];
    } catch (Throwable $e) {
        $writes[] = $case + ['result' => null, 'error' => str_replace($path, '{path}', $e->getMessage())];
    }
    @unlink($path);
}
$result['env_write'] = $writes;

echo json_encode($result, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_PRESERVE_ZERO_FRACTION), "\n";
