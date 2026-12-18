<?php

namespace App\Http\Controllers;

class ShowReport
{
    public function __invoke($year, $month = null) { return 'report'; }
}
