<?php

namespace App\Http\Controllers;

class PhotoController
{
    public function index() { return 'photos'; }
    public function store() { return 'stored'; }
    public function update($photo) { return 'updated'; }
}
