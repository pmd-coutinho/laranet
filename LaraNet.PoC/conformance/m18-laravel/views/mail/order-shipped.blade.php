<x-mail::message>
# Order #{{ $orderId }} shipped

Hello {{ $customer }}, your order is on its way.

<x-mail::button :url="$url">
View order
</x-mail::button>

@if (count($items) > 0)
<x-mail::table>
| Item | Qty | Price |
|:-----|:---:|------:|
@foreach ($items as $item)
| {{ $item['name'] }} | {{ $item['qty'] }} | {{ $item['price'] }} |
@endforeach
</x-mail::table>
@endif

<x-mail::panel>
Delivery takes **3–5** days.
</x-mail::panel>

@isset($note)
{{ $note }}
@endisset

Thanks,<br>
{{ config('app.name') }}

<x-slot:subcopy>
Questions? Reply to this e-mail or visit [our help page]({{ $url }}/help).
</x-slot:subcopy>
</x-mail::message>
