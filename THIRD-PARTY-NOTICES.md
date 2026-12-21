# Third-party notices

LaraNet is released under the [MIT license](LICENSE). Some of its files are ported from, or follow closely, code and
assets from the projects below. Each such file names its origin in a header comment where its format allows comments.
This file lists those projects, their licenses and copyright notices, and the files that come from each. It ships in
every LaraNet NuGet package.

LaraNet is an independent project. It is not affiliated with or endorsed by Laravel, Symfony, the PHP Group or any
other project listed here. "Laravel" is a trademark of its owner.

Not listed here: recordings of Laravel's output used as conformance expectations (`conformance/**/recorded/`,
`cases.json`), `composer.lock` and `package-lock.json` files, and NuGet and npm packages that LaraNet references but
does not copy (for example Markdig, Npgsql, StackExchange.Redis, laravel-echo, pusher-js and @inertiajs/vue3), which
carry their own licenses in their packages.

## Summary

| Source | License | Files in LaraNet |
|---|---|---|
| [Laravel framework](https://github.com/laravel/framework) (`laravel/framework` 12.x) | MIT | `src/LaraNet.Mail/laranet-defaults/Views/vendor/mail/**` and `vendor/notifications/email.blade.html` (Laravel's mail components and notification view); `src/LaraNet.Mail/Resources/themes/default.css` (the default mail theme); `src/LaraNet.Core/laranet-defaults/Views/vendor/pagination/**` (Laravel's pagination views); `src/LaraNet.Core/Pagination/Paginators.cs` and `Cursor.cs` (Laravel's paginators, URL window and cursor); `src/LaraNet.Core/Localization/lang/en/*.json` (Laravel's English language lines); `src/LaraNet.Core/Validation/Validator.cs`, `Validator.Rules.cs`, `Validator.Messages.cs`; `src/LaraNet.Core/Auth/SessionGuard.cs`; `src/LaraNet.Core/Localization/MessageSelector.cs`; `src/LaraNet.Core/Validation/Internal/UrlValidation.cs`; `src/LaraNet.Mail/Notifications/AuthNotifications.cs` (the `ResetPassword` and `VerifyEmail` lines); `src/LaraNet.Testing/Json/AssertableJson.cs`, `TestResponse.cs`, `TestResponse.Json.cs`, `TestResponse.Session.cs` and `Database/DatabaseAssertions.cs` (Laravel's assertion rules and failure messages); `samples/Publishing/Publishing.App/resources/js/i18n/laravel.ts`; test cases in `tests/LaraNet.Tests/Cache/*ParityTests.cs` and `conformance/m15-laravel/make-cases.py` |
| [Laravel Breeze](https://github.com/laravel/breeze) (`laravel/breeze`) | MIT | The account-page text in `samples/Publishing/Publishing.App/lang/en/messages.json` (the `account` lines) |
| [Laravel Vue Starter Kit](https://github.com/laravel/vue-starter-kit) (`b634812983c8757cfc75a3b22b60abc7fa69896d`) | MIT | Page structure, layouts, application components, composables, routes, validation rules, and copy mirrored in `src/LaraNet.Templates/content/laranet-vue/` |
| [shadcn-vue](https://github.com/unovue/shadcn-vue) | MIT | UI primitive components in `src/LaraNet.Templates/content/laranet-vue/resources/js/components/ui/**` |
| [Laravel application skeleton](https://github.com/laravel/laravel) (`laravel/laravel`) | MIT | The Laravel apps used as conformance references: `conformance/laravel-inertia/` and `conformance/laravel-reverb/` (skeleton files, with LaraNet's test routes and scripts added) |
| [Laravel Reverb](https://github.com/laravel/reverb) (`laravel/reverb` 1.x) | MIT | `src/LaraNet.Core/Broadcasting/Server/BroadcastServer.cs`, `BroadcastServer.Http.cs`, `ServerConnection.cs`, `ServerChannel.cs` |
| [Laravel Telescope](https://github.com/laravel/telescope) (`laravel/telescope` `v5.20.0`, `c58a99335e18e61e9911a188b8120aa8c59e0d33`) | MIT | Storage schema, entry/watcher contracts, hide lists, API routes, and dashboard design mirrored in `src/LaraNet.Telescope/` |
| [Laravel Pulse](https://github.com/laravel/pulse) (`laravel/pulse` `v1.12.0`, `8f3a162e48cfd0785d73a5d82e2570f6118666d0`) | MIT | 3-table aggregated storage schema, 10 recorder contracts, Redis Stream ingest format, card data contracts, and dashboard design mirrored in `src/LaraNet.Pulse/` and `src/LaraNet.Pulse.Redis/` |
| [inertia-laravel](https://github.com/inertiajs/inertia-laravel) (`inertiajs/inertia-laravel` 3.x) | MIT | `src/LaraNet.Core/Inertia/HandleInertiaRequests.cs`, `PropsResolver.cs`; `src/LaraNet.Testing/Inertia/AssertableInertia.cs` |
| [Symfony](https://github.com/symfony/symfony) (`symfony/css-selector`, `symfony/mime`, `symfony/http-foundation`, `symfony/validator`) | MIT | `src/LaraNet.Mail/Rendering/CssSelector.cs`; `src/LaraNet.Mail/Mime/MimeWriter.cs`; `src/LaraNet.Core/Localization/SetLocale.cs`; the URL pattern in `src/LaraNet.Core/Validation/Internal/UrlValidation.cs` |
| [CssToInlineStyles](https://github.com/tijsverkoyen/CssToInlineStyles) (`tijsverkoyen/css-to-inline-styles` 2.x) | BSD-3-Clause | `src/LaraNet.Mail/Rendering/CssInliner.cs` |
| [EmailValidator](https://github.com/egulias/EmailValidator) (`egulias/email-validator` 4.x) | MIT | `src/LaraNet.Core/Validation/Internal/EmailValidation.cs` |
| [libxml2](https://gitlab.gnome.org/GNOME/libxml2) 2.15 | MIT | `src/LaraNet.Mail/Rendering/LibxmlHtml.cs` |
| [PHP](https://github.com/php/php-src) 8.4 (`ext/standard`) | PHP License 3.01 | `src/LaraNet.Mail/Rendering/PhpStrings.cs` |
| Michael Rushton's e-mail pattern, as bundled in PHP's `ext/filter/logical_filters.c` | Own notice (below) | The `FILTER_VALIDATE_EMAIL` patterns in `src/LaraNet.Core/Validation/Internal/EmailValidation.cs` |
| [crypt_blowfish](https://www.openwall.com/crypt/) by Solar Designer, as bundled in PHP | Public domain, or a permissive license where that is void | `src/LaraNet.Core/Hashing/Bcrypt.cs` |
| [portable-ascii](https://github.com/voku/portable-ascii) (`voku/portable-ascii` 2.1.1, behind Laravel's `Str::ascii`) | MIT | `src/LaraNet.Core/Support/AsciiTables.g.cs` (shared by `Str.Ascii` and `ContentDispositionFormatter`) |
| [Doctrine Inflector](https://github.com/doctrine/inflector) (`doctrine/inflector` 2.x, behind Laravel's `Pluralizer`) | MIT | `src/LaraNet.Core/Support/InflectorTables.g.cs`, `src/LaraNet.Core/Support/Pluralizer.cs`, and `src/LaraNet.Generators/EnglishSingular.cs` |
| [Argon2 reference implementation](https://github.com/P-H-C/phc-winner-argon2) | CC0 1.0 or Apache-2.0 (used under CC0 1.0) | `src/LaraNet.Core/Hashing/Argon2.cs` |

## Copyright notices

The MIT License text in the next section applies to each of these, with its own copyright line:

- Laravel framework, Laravel application skeleton, Laravel Breeze, Laravel Vue Starter Kit, Laravel Reverb, Laravel Telescope and Laravel Pulse: `Copyright (c) Taylor Otwell`
- shadcn-vue: `Copyright (c) 2023-present unovue`
- inertia-laravel: `Copyright (c) Jonathan Reinink <jonathan@reinink.ca>`
- Symfony CssSelector, HttpFoundation and Validator: `Copyright (c) 2004-present Fabien Potencier`
- Symfony Mime: `Copyright (c) 2010-present Fabien Potencier`
- EmailValidator: `Copyright (c) 2013-2023 Eduardo Gulias Davis`
- portable-ascii: `Copyright (C) 2019 Lars Moelleken`
- Doctrine Inflector: `Copyright (c) 2006-2015 Doctrine Project`
- libxml2: `Copyright (C) 1998-2012 Daniel Veillard. All Rights Reserved.` and `Copyright (C) The Libxml2 Contributors.`
  (libxml2's own wording of the license follows the MIT text below)

Other notices:

- CssToInlineStyles: `Copyright (c) Tijs Verkoyen. All rights reserved.` (BSD 3-Clause License, below)
- PHP: `Copyright (c) 1999 - 2024 The PHP Group. All rights reserved.` (PHP License 3.01, below)
- Argon2 reference implementation: `Copyright 2015 Daniel Dinu, Dmitry Khovratovich, Jean-Philippe Aumasson, and Samuel Neves` (CC0 1.0, below)
## License texts

### MIT License (Laravel framework, Laravel skeleton, Laravel Breeze, Laravel Reverb, inertia-laravel, Symfony, EmailValidator)

```text
The MIT License (MIT)

Copyright (c) Taylor Otwell

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

### libxml2 (MIT License, libxml2's wording)

```text
Except where otherwise noted in the source code (e.g. the files dict.c and
list.c, which are covered by a similar licence but with different Copyright
notices) all the files are:

 Copyright (C) 1998-2012 Daniel Veillard.  All Rights Reserved.
 Copyright (C) The Libxml2 Contributors.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is fur-
nished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FIT-
NESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

### BSD 3-Clause License (CssToInlineStyles)

```text
Copyright (c) Tijs Verkoyen. All rights reserved.
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### PHP License, version 3.01 (PHP)

```text
--------------------------------------------------------------------
                  The PHP License, version 3.01
Copyright (c) 1999 - 2024 The PHP Group. All rights reserved.
--------------------------------------------------------------------

Redistribution and use in source and binary forms, with or without
modification, is permitted provided that the following conditions
are met:

  1. Redistributions of source code must retain the above copyright
     notice, this list of conditions and the following disclaimer.

  2. Redistributions in binary form must reproduce the above copyright
     notice, this list of conditions and the following disclaimer in
     the documentation and/or other materials provided with the
     distribution.

  3. The name "PHP" must not be used to endorse or promote products
     derived from this software without prior written permission. For
     written permission, please contact group@php.net.

  4. Products derived from this software may not be called "PHP", nor
     may "PHP" appear in their name, without prior written permission
     from group@php.net.  You may indicate that your software works in
     conjunction with PHP by saying "Foo for PHP" instead of calling
     it "PHP Foo" or "phpfoo"

  5. The PHP Group may publish revised and/or new versions of the
     license from time to time. Each version will be given a
     distinguishing version number.
     Once covered code has been published under a particular version
     of the license, you may always continue to use it under the terms
     of that version. You may also choose to use such covered code
     under the terms of any subsequent version of the license
     published by the PHP Group. No one other than the PHP Group has
     the right to modify the terms applicable to covered code created
     under this License.

  6. Redistributions of any form whatsoever must retain the following
     acknowledgment:
     "This product includes PHP software, freely available from
     <http://www.php.net/software/>".

THIS SOFTWARE IS PROVIDED BY THE PHP DEVELOPMENT TEAM ``AS IS'' AND
ANY EXPRESSED OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO,
THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A
PARTICULAR PURPOSE ARE DISCLAIMED.  IN NO EVENT SHALL THE PHP
DEVELOPMENT TEAM OR ITS CONTRIBUTORS BE LIABLE FOR ANY DIRECT,
INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION)
HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT,
STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED
OF THE POSSIBILITY OF SUCH DAMAGE.

--------------------------------------------------------------------

This software consists of voluntary contributions made by many
individuals on behalf of the PHP Group.

The PHP Group can be contacted via Email at group@php.net.

For more information on the PHP Group and the PHP project,
please see <http://www.php.net>.

PHP includes the Zend Engine, freely available at
<http://www.zend.com>.
```

### Michael Rushton's e-mail pattern (as quoted in PHP's ext/filter/logical_filters.c)

```text
Copyright © Michael Rushton 2009-10
http://squiloople.com/
Feel free to use and redistribute this code. But please keep this copyright notice.
```

### crypt_blowfish (Solar Designer)

```text
Written by Solar Designer <solar at openwall.com> in 1998-2015.
No copyright is claimed, and the software is hereby placed in the public
domain. In case this attempt to disclaim copyright and place the software
in the public domain is deemed null and void, then the software is
Copyright (c) 1998-2015 Solar Designer and it is hereby released to the
general public under the following terms:

Redistribution and use in source and binary forms, with or without
modification, are permitted.

There's ABSOLUTELY NO WARRANTY, express or implied.

It is my intent that you should be able to use this on your system,
as part of a software package, or anywhere else to improve security,
ensure compatibility, or for any other purpose. I would appreciate
it if you give credit where it is due and keep your modifications in
the public domain as well, but I don't require that in order to let
you place this code and any modifications you make under a license
of your choice.
```

### Argon2 reference implementation (used under CC0 1.0 Universal; offered under CC0 1.0 or Apache 2.0)

```text
Argon2 reference source code package - reference C implementations

Copyright 2015
Daniel Dinu, Dmitry Khovratovich, Jean-Philippe Aumasson, and Samuel Neves

You may use this work under the terms of a Creative Commons CC0 1.0
License/Waiver or the Apache Public License 2.0, at your option. The terms of
these licenses can be found at:

- CC0 1.0 Universal : http://creativecommons.org/publicdomain/zero/1.0
- Apache 2.0        : http://www.apache.org/licenses/LICENSE-2.0

Creative Commons Legal Code

CC0 1.0 Universal

    CREATIVE COMMONS CORPORATION IS NOT A LAW FIRM AND DOES NOT PROVIDE
    LEGAL SERVICES. DISTRIBUTION OF THIS DOCUMENT DOES NOT CREATE AN
    ATTORNEY-CLIENT RELATIONSHIP. CREATIVE COMMONS PROVIDES THIS
    INFORMATION ON AN "AS-IS" BASIS. CREATIVE COMMONS MAKES NO WARRANTIES
    REGARDING THE USE OF THIS DOCUMENT OR THE INFORMATION OR WORKS
    PROVIDED HEREUNDER, AND DISCLAIMS LIABILITY FOR DAMAGES RESULTING FROM
    THE USE OF THIS DOCUMENT OR THE INFORMATION OR WORKS PROVIDED
    HEREUNDER.

Statement of Purpose

The laws of most jurisdictions throughout the world automatically confer
exclusive Copyright and Related Rights (defined below) upon the creator
and subsequent owner(s) (each and all, an "owner") of an original work of
authorship and/or a database (each, a "Work").

Certain owners wish to permanently relinquish those rights to a Work for
the purpose of contributing to a commons of creative, cultural and
scientific works ("Commons") that the public can reliably and without fear
of later claims of infringement build upon, modify, incorporate in other
works, reuse and redistribute as freely as possible in any form whatsoever
and for any purposes, including without limitation commercial purposes.
These owners may contribute to the Commons to promote the ideal of a free
culture and the further production of creative, cultural and scientific
works, or to gain reputation or greater distribution for their Work in
part through the use and efforts of others.

For these and/or other purposes and motivations, and without any
expectation of additional consideration or compensation, the person
associating CC0 with a Work (the "Affirmer"), to the extent that he or she
is an owner of Copyright and Related Rights in the Work, voluntarily
elects to apply CC0 to the Work and publicly distribute the Work under its
terms, with knowledge of his or her Copyright and Related Rights in the
Work and the meaning and intended legal effect of CC0 on those rights.

1. Copyright and Related Rights. A Work made available under CC0 may be
protected by copyright and related or neighboring rights ("Copyright and
Related Rights"). Copyright and Related Rights include, but are not
limited to, the following:

  i. the right to reproduce, adapt, distribute, perform, display,
     communicate, and translate a Work;
 ii. moral rights retained by the original author(s) and/or performer(s);
iii. publicity and privacy rights pertaining to a person's image or
     likeness depicted in a Work;
 iv. rights protecting against unfair competition in regards to a Work,
     subject to the limitations in paragraph 4(a), below;
  v. rights protecting the extraction, dissemination, use and reuse of data
     in a Work;
 vi. database rights (such as those arising under Directive 96/9/EC of the
     European Parliament and of the Council of 11 March 1996 on the legal
     protection of databases, and under any national implementation
     thereof, including any amended or successor version of such
     directive); and
vii. other similar, equivalent or corresponding rights throughout the
     world based on applicable law or treaty, and any national
     implementations thereof.

2. Waiver. To the greatest extent permitted by, but not in contravention
of, applicable law, Affirmer hereby overtly, fully, permanently,
irrevocably and unconditionally waives, abandons, and surrenders all of
Affirmer's Copyright and Related Rights and associated claims and causes
of action, whether now known or unknown (including existing as well as
future claims and causes of action), in the Work (i) in all territories
worldwide, (ii) for the maximum duration provided by applicable law or
treaty (including future time extensions), (iii) in any current or future
medium and for any number of copies, and (iv) for any purpose whatsoever,
including without limitation commercial, advertising or promotional
purposes (the "Waiver"). Affirmer makes the Waiver for the benefit of each
member of the public at large and to the detriment of Affirmer's heirs and
successors, fully intending that such Waiver shall not be subject to
revocation, rescission, cancellation, termination, or any other legal or
equitable action to disrupt the quiet enjoyment of the Work by the public
as contemplated by Affirmer's express Statement of Purpose.

3. Public License Fallback. Should any part of the Waiver for any reason
be judged legally invalid or ineffective under applicable law, then the
Waiver shall be preserved to the maximum extent permitted taking into
account Affirmer's express Statement of Purpose. In addition, to the
extent the Waiver is so judged Affirmer hereby grants to each affected
person a royalty-free, non transferable, non sublicensable, non exclusive,
irrevocable and unconditional license to exercise Affirmer's Copyright and
Related Rights in the Work (i) in all territories worldwide, (ii) for the
maximum duration provided by applicable law or treaty (including future
time extensions), (iii) in any current or future medium and for any number
of copies, and (iv) for any purpose whatsoever, including without
limitation commercial, advertising or promotional purposes (the
"License"). The License shall be deemed effective as of the date CC0 was
applied by Affirmer to the Work. Should any part of the License for any
reason be judged legally invalid or ineffective under applicable law, such
partial invalidity or ineffectiveness shall not invalidate the remainder
of the License, and in such case Affirmer hereby affirms that he or she
will not (i) exercise any of his or her remaining Copyright and Related
Rights in the Work or (ii) assert any associated claims and causes of
action with respect to the Work, in either case contrary to Affirmer's
express Statement of Purpose.

4. Limitations and Disclaimers.

 a. No trademark or patent rights held by Affirmer are waived, abandoned,
    surrendered, licensed or otherwise affected by this document.
 b. Affirmer offers the Work as-is and makes no representations or
    warranties of any kind concerning the Work, express, implied,
    statutory or otherwise, including without limitation warranties of
    title, merchantability, fitness for a particular purpose, non
    infringement, or the absence of latent or other defects, accuracy, or
    the present or absence of errors, whether or not discoverable, all to
    the greatest extent permissible under applicable law.
 c. Affirmer disclaims responsibility for clearing rights of other persons
    that may apply to the Work or any use thereof, including without
    limitation any person's Copyright and Related Rights in the Work.
    Further, Affirmer disclaims responsibility for obtaining any necessary
    consents, permissions or other rights required for any use of the
    Work.
 d. Affirmer understands and acknowledges that Creative Commons is not a
    party to this document and has no duty or obligation with respect to
    this CC0 or use of the Work.
```
