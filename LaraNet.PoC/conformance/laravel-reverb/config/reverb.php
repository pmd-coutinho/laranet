<?php

// The apps the M12 differential run uses. LaraNet's conformance host (../broadcast/host) serves the same apps.
$app = fn (array $overrides) => array_replace_recursive([
    'options' => ['host' => '127.0.0.1', 'port' => 18080, 'scheme' => 'http', 'useTLS' => false],
    'allowed_origins' => ['*'],
    'ping_interval' => 60,
    'activity_timeout' => 30,
    'max_connections' => null,
    'max_message_size' => 10_000,
    'max_channels_per_connection' => 1000,
    'accept_client_events_from' => 'members',
    'rate_limiting' => ['enabled' => false, 'max_attempts' => 60, 'decay_seconds' => 60, 'terminate_on_limit' => false],
], $overrides);

return [
    'default' => 'reverb',
    'servers' => [
        'reverb' => [
            'host' => '127.0.0.1',
            'port' => env('REVERB_SERVER_PORT', 18080),
            'path' => '',
            'hostname' => '127.0.0.1',
            'options' => ['tls' => []],
            'max_request_size' => 10_000,
            'scaling' => ['enabled' => false, 'channel' => 'reverb', 'server' => []],
            'pulse_ingest_interval' => 15,
            'telescope_ingest_interval' => 15,
        ],
    ],
    'apps' => [
        'provider' => 'config',
        'apps' => [
            $app(['key' => 'test-key', 'secret' => 'test-secret', 'app_id' => '1001']),
            $app(['key' => 'all-key', 'secret' => 'all-secret', 'app_id' => '1002',
                'accept_client_events_from' => 'all', 'max_connections' => 2, 'max_message_size' => 200, 'max_channels_per_connection' => 2]),
            $app(['key' => 'origin-key', 'secret' => 'origin-secret', 'app_id' => '1003',
                'allowed_origins' => ['allowed.test'], 'rate_limiting' => ['enabled' => true, 'max_attempts' => 3]]),
            $app(['key' => 'none-key', 'secret' => 'none-secret', 'app_id' => '1004',
                'accept_client_events_from' => 'none', 'rate_limiting' => ['enabled' => true, 'max_attempts' => 2, 'terminate_on_limit' => true]]),
        ],
    ],
];
