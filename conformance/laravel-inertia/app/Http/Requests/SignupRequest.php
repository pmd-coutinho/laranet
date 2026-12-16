<?php

namespace App\Http\Requests;

use Illuminate\Foundation\Http\FormRequest;

/**
 * The rules and messages of LaraNet's test SignupForm (tests/LaraNet.Tests/BrowserM9Tests.cs). A form request, so
 * that Precognition validates it before the route's action, as LaraNet's form dispatchers do.
 */
class SignupRequest extends FormRequest
{
    public function rules(): array
    {
        return [
            'name' => ['required', 'max:20'],
            'age' => ['required', 'integer', 'between:13,120'],
        ];
    }

    public function messages(): array
    {
        return [
            'name.max' => 'The name may not be longer than 20 characters.',
            'age.required' => 'The age must be between 13 and 120.',
            'age.integer' => 'The age must be between 13 and 120.',
            'age.between' => 'The age must be between 13 and 120.',
        ];
    }
}
