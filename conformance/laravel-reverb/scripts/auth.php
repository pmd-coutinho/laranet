<?php
// M12: /broadcasting/auth bodies as Laravel builds them (pusher-php-server through Illuminate JsonResponse), the
// goldens of BroadcastingApiM12Tests.
//   nix shell nixpkgs#php84 -c php scripts/auth.php
require __DIR__.'/../vendor/autoload.php';
$master = str_repeat("\x02", 32);
$pusher = new Pusher\Pusher('test-key', 'test-secret', '1001', ['encryption_master_key_base64' => base64_encode($master)]);
$out = function ($response) { echo (new Illuminate\Http\JsonResponse(json_decode($response, true)))->getContent(), "\n"; };
$out($pusher->authorizeChannel('private-orders.1', '123.456'));
$out($pusher->authorizePresenceChannel('presence-room.1', '123.456', 7, ['name' => 'Ada <b>/é', 'admin' => true]));
$out($pusher->authorizePresenceChannel('presence-room.1', '123.456', 'u-1', true));
$out($pusher->authorizePresenceChannel('presence-room.1', '123.456', 'u-1', []));
$out($pusher->authorizeChannel('private-encrypted-chat', '123.456'));
