<?php
// M17 benchmark: PHP's password_hash/password_verify at Laravel's defaults (config/hashing.php): bcrypt cost 12, and
// Argon2id with memory_cost 65536 KiB, time_cost 4, threads 1. Run with a temporary PHP from nix:
//   taskset -c 0-7,10-15 nix shell nixpkgs#php84 -c php scripts/bench/php-hash-bench.php [iterations]
$n = (int)($argv[1] ?? 20);
$password = 'correct horse battery staple';
printf("# php %s | iterations %d | argon2id %s\n", PHP_VERSION, $n, defined('PASSWORD_ARGON2ID') ? 'available' : 'missing');
$cases = [
    'bcrypt cost 12' => [PASSWORD_BCRYPT, ['cost' => 12]],
];
if (defined('PASSWORD_ARGON2ID')) {
    $cases['argon2id 65536/4/1'] = [PASSWORD_ARGON2ID, ['memory_cost' => 65536, 'time_cost' => 4, 'threads' => 1]];
}
foreach ($cases as $name => [$algo, $options]) {
    $hash = password_hash($password, $algo, $options); // warm-up
    $make = [];
    for ($i = 0; $i < $n; $i++) {
        $t = hrtime(true);
        $hash = password_hash($password, $algo, $options);
        $make[] = (hrtime(true) - $t) / 1e6;
    }
    $check = [];
    for ($i = 0; $i < $n; $i++) {
        $t = hrtime(true);
        if (!password_verify($password, $hash)) { fwrite(STDERR, "verify failed\n"); exit(1); }
        $check[] = (hrtime(true) - $t) / 1e6;
    }
    sort($make); sort($check);
    $med = fn($a) => $a[intdiv(count($a), 2)];
    printf("| %s | make median %.2f ms (min %.2f, max %.2f) | verify median %.2f ms (min %.2f, max %.2f) | %s |\n",
        $name, $med($make), $make[0], end($make), $med($check), $check[0], end($check), substr($hash, 0, 30));
}
