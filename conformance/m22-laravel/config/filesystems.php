<?php

// The recorder's app: the local disk does not register Laravel 12's storage routes, so route:list shows only routes/web.php.
return [
    'disks' => [
        'local' => [
            'driver' => 'local',
            'root' => storage_path('app/private'),
            'serve' => false,
            'throw' => false,
        ],
    ],
];
