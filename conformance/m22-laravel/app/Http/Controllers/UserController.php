<?php

namespace App\Http\Controllers;

class UserController
{
    public function home() { return 'home'; }
    public function health() { return 'ok'; }
    public function index() { return 'index'; }
    public function store() { return 'store'; }
    public function show($user) { return 'show '.$user; }
    public function update($item) { return 'update '.$item; }
    public function destroy($user) { return 'destroy'; }
}
