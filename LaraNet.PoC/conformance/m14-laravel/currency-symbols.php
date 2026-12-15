<?php
// The currency symbols LaraNet's Number.LanguageSymbols table holds: ICU's symbol for each currency in each
// language, as PHP's intl writes it. Regenerate with ./run-laravel.sh and copy the lines into Number.cs.
$currencies = ['USD', 'EUR', 'GBP', 'JPY', 'BRL', 'CHF', 'CAD', 'AUD', 'CNY', 'INR', 'KRW', 'MXN', 'SEK', 'NOK', 'DKK', 'PLN'];
foreach (['en', 'pt', 'es', 'fr', 'de', 'it', 'nl'] as $language) {
    $pairs = [];
    foreach ($currencies as $currency) {
        $formatter = new NumberFormatter("$language@currency=$currency", NumberFormatter::CURRENCY);
        $pairs[] = "$currency=".$formatter->getSymbol(NumberFormatter::CURRENCY_SYMBOL);
    }
    echo "        [\"$language\"] = \"", implode(';', $pairs), "\",\n";
}
