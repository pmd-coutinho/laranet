<x-mail::message>
## {{ __('Hello :name', ['name' => $name]) }}

You have {{ $count }} new {{ $count === 1 ? 'message' : 'messages' }}.

- First point
- Second point with `code`

> A quote

{{ __('Regards,') }}<br>
{{ config('app.name') }}
</x-mail::message>
