<?php
// The PHP half of the M17 crypto corpus (see generate.py): crypt() over raw bytes and password_hash() round trips.
// Reads {"crypt": [[passwordBase64, setting], ...], "passwordHash": [[passwordBase64, algo, options], ...]} on stdin.
$in = json_decode(stream_get_contents(STDIN), true, flags: JSON_THROW_ON_ERROR);
$out = ['php' => PHP_VERSION, 'crypt' => [], 'passwordHash' => []];
foreach ($in['crypt'] as [$password, $setting]) {
    $out['crypt'][] = crypt(base64_decode($password), $setting);
}
$algos = ['2y' => PASSWORD_BCRYPT, 'argon2i' => PASSWORD_ARGON2I, 'argon2id' => PASSWORD_ARGON2ID];
foreach ($in['passwordHash'] as [$password, $algo, $options]) {
    $bytes = base64_decode($password);
    $hash = password_hash($bytes, $algos[$algo], $options);
    $info = password_get_info($hash);
    $out['passwordHash'][] = [
        'hash' => $hash,
        'verify' => password_verify($bytes, $hash),
        'verifyWrong' => password_verify($bytes.'x', $hash),
        'algoName' => $info['algoName'],
        'options' => $info['options'],
    ];
}
echo json_encode($out, JSON_UNESCAPED_SLASHES | JSON_THROW_ON_ERROR);
