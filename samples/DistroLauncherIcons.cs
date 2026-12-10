// Simple Icons (0f54c2ddbf50ec971b8ae81da3188617a0aead10), rasterized as 40 px PNGs.
// https://github.com/simple-icons/simple-icons/tree/0f54c2ddbf50ec971b8ae81da3188617a0aead10/icons
using Aprillz.MewUI;

internal sealed class DistroLauncherIcons : IDisposable
{
    private readonly Dictionary<string, ImageSource> _images = new(StringComparer.Ordinal);

    public ImageSource Get(string? id)
    {
        string key = id ?? "tux";
        if (!_images.TryGetValue(key, out var image))
        {
            image = ImageSource.FromBytes(Convert.FromBase64String(Png(key)));
            _images.Add(key, image);
        }
        return image;
    }

    public void Dispose()
    {
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear();
    }

    private static string Png(string id) => id switch
    {
        "almalinux" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAGK0lEQVR4nL2YS1bbShCGq2zDFGcFiBVcWAFkyuPgrABzQsYhK8BZQcg4JJgVYE6A" +
            "KWYFOCtAWUHEFD/6ftW2bEmWAOPc+53T6ZIsdf9VXV0tovICdjZ/7Dpxq1JyUaVSPmu19iNu/y88K3Br8+SUri4TOguL5bfziqxtnq7SSet6v0NX" +
            "yJMCbZCu9O8wU/DS18vrg8OtrZM9LuXq6uCMLpednR/rdFIu6y9zqlY7rXYf+zfcWqUZ5vA7fgslB6UVsr39bcMN1AZLoeJu6dpO9IjeCBeESa4n" +
            "0Rg5d44ZCKhKVFkor3W7/YY42eNWks7V9cEa/RRKKwRvA7y9x0yBwM/M+NE5qXI5RPXT1dX7Yywvrqf9m9TvkPveCKK4khfFJwUaO5vf6wNxp5gx" +
            "F7Q/tLpM+E0EAgFzqtft3+WJgAtmDIjgP9gpeF/ppsi9mcRyaDAYBDz6RtU5N/C5U5cEWnJvLy8/tAXIyxsEbEgBFsVEanjs3uX1h4bkoLRciEQ2" +
            "mYt4wPsq/VTOMvEtXRtBdRFZphmdUlk+D/pS5/eqSqn58/p9UwpQWi5bW98PxbkvmE+jcsYurgsQvaaMNgAD+52OGTvbwVymDVFpi+HYYIvlT+Rf" +
            "xNUUjJPP9ua3Bp4fYU5Q+VUqSaNcLrcF+o+DWllKnXj3bm+d/HHD3BvnZExOLk9IOJmlUODOzkmNZTjHjPmNp6tFnhoUdUfHqJMdnWT8ewaW+pYc" +
            "3JAcCgWyLKkS89QgMbEAauJaHNUk/B5KcpljXhNBI5lTBhFcIYKhFIAAR1dYMqw+0vnjzQLQ6/UCGWiNM74VV4EsuQPFMIgldygiSzR7uEXiv8PM" +
            "BYERke48F+lZYM6nMa85stoyEgmFZycCWwis/ucCbcc5pcSoe2ehH4ls8dMyjT0gkTg9riyWviI04pbHvyeDelYgKxF0u4OPlK0NSdTV4TjUSZUW" +
            "OXjGrSmUliJT/0KitWYimKTae+w33PAUWaIZoZbkOPmNaFEkB2uYJsxS5AtmXZ5BEctY+z9/HrS4HDMlkPrXpv6tY8Y0mXCf3mOTWv1z9gHr2wjq" +
            "Yxxtvwnoifo5S/7bqYackqEkYA57d5eWQhMF3uA6TU79s6faCws+7yKuXoQJlEUJn3oHZ1l6Uifz8cCqrfBeKOAFbm9+PyIidTFUecGtYO3SxmjG" +
            "s79FXkCI+mfyuCGgLGmDcB9hTyBi4mQFa5lmPOBVgFcRdi6jiEU8E44+GvaSqVGEbaxB5ghMCSSp7+kDyUJ1R+QeFnb+0RVj4uwDlS9mW5qIW6zK" +
            "ybETWcext/G9LCyxbaI7zEBGKCdWZbFSi98xgWYs0VIoS8oEHzGl6OgyYnE8e0GpqMuI0eShiNwTyTX6FKMon2IGMuShJHo4UOdUpUpluEBkyBJ7" +
            "T72QMcPorWMFAkThDQ9HmClseaxeOr5geGaFZ0JJEKeP4mwyfwnKPV0gEx746K2J03Mbi2sWTSKhDqv3tNs/lvFyypk6iVxSdGaJLWpdpb6Nvpzx" +
            "fD/vo5Oxxx8cSQc44zu8+w+mR3HADTdlIGk6yj9T4CHPZxhunFCGJ4G1ITiUXNossRgmGkcxcxgwxPSfATG8Nw0CI7ol2pPw8njSIhDYROCeLdnl" +
            "1cEbbsX5d4M5BCd5ZkMmVcOjbBjmmMZya5DZ+in4slZ1h3ZyyDPEeYg5XmafIon/EPBCynqcqYc+L3MFGt5Lp3U2VSAe7YjwfzOLlaZNIgmI+Kmq" +
            "1CqOknK9z3MTkpuQCf1ff37sRAQR6Oue5WzvsVd3WooWFkotm6dQ4Etg+fbESUNEAgFERkmRTGil5g4zEIgF2n2EHHJLKlJpxc/nobSZISrnjvkx" +
            "i2iqaOiE0iGTDRULlBl4lUAi1xF2JuZMULBnnm/mF4zsAU8O3dK1sapEti75FeACgTX6mVDaqxjtzlWW7bhSqYS9Xn+X22JHFPnV5Ld1Lsfw3MzL" +
            "a7xaYIyVDH8WZ44ox58EMkwDf8bmnTQvYW6BlJgW3S5tAqcOp8tbKyeviVqSvyEwFJFlWgrybe6xjbkHIRfb2Xxj1F9EcBVrbuYXyDJyKrQwl2iG" +
            "P6LmXdqYuQUanAz+iBLIOwrn4V+XVEddW/7tPQAAAABJRU5ErkJggg==",
        "alpine" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAADZ0lEQVR4nN2YXU7bQBSF742l5gnwDuquoGYFhBVAH0MrASso3UAz6QroCghSmzyS" +
            "riBmBYQV4O7ATZ6ClEzPNbHxv41qh6ifFHlmbA9fxnOPI5i2nP9H0Ox+O8ChNrzR11scSmF8Stk9UUpr3UOzNpi5PxsqRSWUCppnylo96jutyUS3" +
            "NpjJa73hd95AeejmUiq421UDTfoUzdph4uvZSJ1RAYWC5ifVWS71BM3GMAw+9H4oh3IoFNzp9kSuQ83izEf9QxwzYXwy2TnB0mt9hWbzMJ/Ph2pA" +
            "GWQKojDM1QKFQWTRBmAit9Xm/ayCwbk0TcRKGXmxkxLE6lnLhX5Ac+MYbT92XIqQEkRh3OBwjE8F+N5o0/FyQWMi/R4D/8oYBfMBx5CY4MtixZfr" +
            "4Bt7WHUTkk5SEjn3RzNdsKZLZOkehkoxjHjsxAR3uz0pDBvNEp7l0PFJSopci3HNUE3NE2WvNDlVJCE0nY36+2j6oP9E9VhJywUEkpjUCuQw7PMS" +
            "SVRMGDuYCzdjYrxvH8rft/lyATIXLXDNSI3RjVFVMvqe9gURK5da689oFpCWExlU/I3B/CW2WhinR7KiYwHVJfk7YueCMVmFWMmWQ5hPNPas/40J" +
            "mzsiJOdlJZct3pv/7F1jKKSqpMQOI1YmaHcol2I5dH3yJP09yfpuNuyfYyikoqQDQeUQ6QPKJFsOf3SM3euhqI4wFFK/JN8WPOJ8OQPZtkKYY9/2" +
            "MByjTkn/EeOYUSTFcvLHcY/CPSlBgWuQDIsEbf/m1YLcyAWOYXA/SPSn83oiTd1qKdn0RYJCUhJzyJO6QrODc4Oo5M7H/inrFRaJTHSxexDybbJk" +
            "gRh9n6ygxklIk4sJ7eBmAX3sP/JwzqIC5DrcN2X44VobQyEYczHm4hob15gYeiYZ1AEomCmtX1WvB9/PR8pGwycm+LIfC82ArXUYbC0hJijgUY/x" +
            "qI/Q3DzMv/Boj9EKSQmuN/MDmhtlXRg2CsOlCClBoaxCmwCxUu0nv4BVRKzQFLHzFt3Gwer9Xq+eh26MTEEBe/GMErHTGJFYSZIrKCB2HMp9T9cF" +
            "3yJWOpRDoeAmYscw4rGSpFBQ2Op/HgkoGGtdMHvo1gbkJFb89y26uZQKCk3ETl6sJKkkKMh+pBop2ndRKgu+Flsv+BfOZi2xGC4ZuwAAAABJRU5E" +
            "rkJggg==",
        "arch" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAADjElEQVR4nM2Y3U4TQRTHz1kagwmh9YqqF7SXxkjLE1DeoDwB5dJAk/oELk9gTSFe" +
            "sn0C4QmoT9AWY7xsuVDLlUAwIi4d/0M/UujM7uyHgV9y2LPbnTOH/07PmS3TAye2BJ/vfsnjQN82X7ZwiI3YEkzX2g6BXjlXohiJJcHMXif1++L8" +
            "J1x6PDf/pLuRPYUbC7Ek+HSnXekLegeXLKY3P7ZyVbixEEuC6Z12RwjKEGCmbm8rl4UbCwyLRLr2uSCofwh3zAzx2vfy0j7cyMSQYNsRROtwxzCJ" +
            "Rq+cX4UbGYaFJv3ha0a4Vx24UySsxHIcJSdagrW2LYjewp0CgetxlBzECcewtHTgpmBKOPEo23v9oksRCJ3gZGnRgeCRVUSMcMjW5vb/NhAiSR5E" +
            "LdyhEkzvHpVEXyTxCA+E+2cfYXK4rAQTbENFm0KC8cEZFWZZTlD1tgVdVxFKl+QpVMyGVTFwgkP19uCOYRYOCc4KohWcToFJQquIscEYqUfBCK0i" +
            "w4xRqWcKJgqlIsaZE1K9EaFUZJgRUdSb4P1JOVfB0RijBGXXuPx13oyg3hiUpkDdhWG+ePXcoGDCOtZiiQzB/d5I9fx6blCCqOiboJF6TAcsrCo8" +
            "0C+JO/vDu2BSYxVxr57hfq8JNwVTggDbmMymCUw2Eqb7RcTXA/Uc4aEGWt0xds4ZUoCxDaHpLBKMNdp1M0zJUL0OXC1s8UZvc8khBc9qR8VrEh/h" +
            "amGyVnvlVw3yQJvgQq2F4FyEqwWF13MrtVBrCxy0mKjIsClUb2rTiPZJOZ+Ho0X9mMUZJj0VxIs48X0DxL3TpGutQwQokAcY+AlfjgJ5oE5QjsU2" +
            "zbLq1BcFnKx4vUcz7BYma0eCgaETHIEYNiUe1eGSri4y7BbmGwLRwiNehqPFL0GJVHN2LrnW1axlho0xqV8DxBl2qY2TrVwRJ1rwJani3hKmSZIH" +
            "8ueSGU6sqeriOEG/lob/9Bh/nRkrsa8K5MXgBcstIUZREC/ikgrldoxhN+Bx2ELR0nBDnchy/OqVKbJC6NohT3QlWYfJdTO4NjhBUW7CTcEAHiHU" +
            "QlOv6hZvVOSc5F7ZAqpiriQu3YA5bzYSg89HCY5bmqxRXJ2dm6/elfp/IZfW5cV5BYlWkF4SCdWhYomG8HB9NOUH+MrbMnu6BwaKSUVpfaQiAYZ6" +
            "shY5owv3jRTsuu8WoaJNAMI9bP4BoJOvtKNZVU8AAAAASUVORK5CYII=",
        "centosstream" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAFFElEQVR4nK2XT27bRhSHfzNKEKNICuUEcQ5QQz2BlRNUPUHkZVEkUjYtvIqyMtpN" +
            "lARFl6ZPUPUEVm5AuAeIcoK6fxYOGs70e7RoUBIpy6Y+mCI5w3nzcd4MSTttkbdfHfUl7T//4/CA/VZwbFthLjd0TmmMituSdGyNedc56sZM4wet" +
            "ne5B+uL83d5REuXT52c/jqluRGPBXzo/d7IsM7meyVGUw4hO2E0YyUQNaCSYy4Vscter+116OFOJ487r9j/ZxVTSuIlkpaClTEH7HK4lyg35mToX" +
            "bd59LESK9tS3FeNQzo2d4jlV9Xi9f5YeTrVEpeCbvaORl3bllaiCGHxHCiPnfZ/9uYA5OEKwKyjaB2kmcFE9dopOE3YrFNcOzg5HWsKxrWAdCKoa" +
            "FGlt+Vbv+/SHlKIc5tx0QdBrWozIdem2EQ9B3ar+biRYJ2esEzTWSW5N8O3e0Yw5N1ruwLhO0Pi1c7T7X6YPd1t6XF5UjQUtsAVsOoL/hk+nMcY3" +
            "XJcUMQWNBOm4L+KzHVjgOkmuqxVclruMEU5Z4RPOD24tyOqbidcXKemRmgnHYwLOO1iUrBOslrtsG0I2jPaYaml2Y0Ev9w1BHW+I/PVlHZUnebkj" +
            "k6wSvK+dtE7O2nCp8tdiFD3p48aCNBrTqFvIUZSzTtJed5R1BZeCPlWIL+MaOaOIyUfG9NnZ4ZCiBVYEGYm+aMcdvaq6oyKgliRZ3TPOuwITdHID" +
            "xuUFZVfXLMsV2BzkQX/KYT7PVWJBcC5nn0zTIJ1XCRrVkuG05f2TL3R3lqdV7sS+Zi7r6uUME1RQL5I1zWNqzpVgIWdp/TtcDFkgj3SnlagG/zm0" +
            "g1NCgFFskc4sO6FYjNyfpNXBMTFmC9fU4LLQCYoPv/Q74/KNC2i7KGdzzu7IVpU2AIkeO2PcarVS5mKHYyo0ktQm9Sn7TUhMajk7blmO4xuxHFCw" +
            "SVrXUY7pWLEJuY8IvritYD7n5qtV0FTQYOCOWQv8wdu9n4Z8rz297+89MUkq+5Kesl2P0y4/bdqfeN9KSil+yQ8pjilnm3BS3CD953I8dvqO8xwK" +
            "+0zsgUnaIvHSrmq+By/x7RjiMRKvnA9pDLwOo/6iQsQhKe7Eec1iCAnX8u0YakXt+zIqtO2pgceVnMCxXUFln+ADmrwP1zxmymm1dkQaPfA7HaqV" +
            "zx/nk5s8ZmxRsuAeleWMBUEj7wyHdQ/qFTkWGds5513B5YOasqghZcl1kiYYg/uNafJ7Wc4gziosnDFV+5Zum5MU5dTJscC6jNqEsq7ABO1VF7Mw" +
            "EiuR8rWSxGGq6CHX9dgvUCloHTDcPdIdC8l1clbP+ZTyrsDaFx8LiE+1RpJ2Jvc1GZtUZaxWUIDkDMnBHR+//UwK6uQ4FmUrgsXnVp0kK35gc84W" +
            "o83BGwtaAzrui+yyHVgH8/MFOYPySkFBjeSUzic252wO3lpQUHyeI9FXhZxBXa2gsSxZxBQ0FjQsiK20B/7e42U54zpBI5cMnz44pky5zmI3FjRY" +
            "3QlP4MrX4iaCXHNsc87SqhJbEzTopG8Lp1jdFOVQXiuYj1x28bpKzriVICt4n4BTVeJ6/ECc8JPDyD4pC9L+Ee1nylm9vgxtd+ON/ieZ35HW4PnW" +
            "I/AAiTeBtwhCMwQTQdF++RqqaimPeJlKwU0hrZXpNiyt5Qe7bkkjQaNKcltyRmNBoyzJqbYlZzi2rVBIcsik346csTVBwyQF25Iz/gfA5OzzDCCO" +
            "1wAAAABJRU5ErkJggg==",
        "debian" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAEvUlEQVR4nM2ZX1IbRxDGu2dNoAooiwNAlhNYFHJV3rKcINJLIj0hn0DKCZBPEHEC" +
            "iyeRvFg5AfJbqhDl5QQs4gDIhVIFxruTryULVtrValYIx7+qZVr7rz9N9/Q0wPREmvZPtgq+7GuiDJN2Walzn6xeyfvHk2sy0hOYW2DTzjns6wrM" +
            "PI7pMLv40VhWq0cFr93DmVSkFiizwv6Xd0TaoTQwQRx7eC6zrNZ3TMUaC3xvO5m7oH8AB2XSlMGp+RGxmtrL1vqbWUKNBH4Vd0JaZ/FxHKZPmrhu" +
            "KW4t0aoXdijPfaYbJwgoD0d5iHqJ048wu8tqbS/8zCR4LhlxEidOM11iaK+o9WqSgxHyntvgps6a9vHxkRkiGUcix5u5E8hxKIRmflvqdmo0B83N" +
            "12Wm4B3MENwuXnX2YERgHFP5097Na5/ewxwi4dSqumKttqZ9YxOOt3JVROQPmI8w/17sduqwxogVKOEQAcdbuxfIG5uGnCOpHTkP+8kgMi3E4heY" +
            "Q5h6xe7ZBqwxGMcYIg4DfQ76Fa11jYBmOip1z8q0QMTPXXDjYQJeQgUiwy5ZVCt5nTaFiAgUvhbhE5jCefHqLItx4SBCdQisILyuVi8KFvmZX71T" +
            "F5ceiAiUb/aw2vDNUFRt07AOinhwf4DXZjVpCVdbEV/8oNYO497xl/06G/jBR5h4hA61WqpPbo0RgQMn/v0FTAntJUJrkwGyOomDGqMmomw0woIk" +
            "IkQvvEnnwvHmrsYA+G+s5DyMMaIC4WhUBjSpN6Wr0wbNQGbCD4IWqSUnTkQSzc1cG03GzzBbSKUCxjEiAkerK83sIZculFKFyfwxYSRQE38oXXUc" +
            "miAicPQAISew7Ks4lciwVnI5LjwmhPz1kO/b4dQQpgo03S1kxtnSjd+8sxY+JiK5OFlGRv5gniPEWYxjTBXIFhWMnOJ+iqlfpmCRuBhekelOIg5F" +
            "oLZ4z8Sp3E9M7VmzLeVrMnwCtr2P2Pay2KU24q4vRCCzdmflq6z0yXZMzkkdxII8mtYVPVkgZqCKVV+BwG18TAVW/zUG1orz03wxjjHSChwU9uDe" +
            "1cT1yTDLDPlo8ePeM6q3s2ptVOBWrsZaH8i0ow6WKQHJq1vqZxVESFumLLVjUgsfxBn4iAgchAy9GmbkQ1zhnGQ4S1aPfN8Rp8SqWuyeHuJSBLk3" +
            "8KUPRANsWGcjAqVWDToZJg8v2MapmQxm0v83j8WSgfMaEV0TqbpS5MIm/E6SxZfO45qDWbskxeW4sMfBOCKgNmkMZBqyERI6Ym2ToMlBLmeIydbS" +
            "67H2lKKWSW0NM0XgcD/GVQ8t/tukJI5Dtr+AuAdzwAqtuXElxIRYgeJAkh6m3PEJfVo2bZeyKGIFCs2tXQ9N64+4oweBO9+fQOTTYFUKhivuOZgq" +
            "UMBicTG8wl3GK3rRMI6pPJQcYNrdLJpEgQL2yzpKRgV3/i+5OFOgECo7PYR6A6e+GUYCZae482/aNMzHb7pgjAQKIvLW77cYnQ4xu/jVcm/e4psG" +
            "Y4EjUB8bqI/7IhIt+g5OPSupBQqy06ABqONhjR27Pu/fn02Aj/kYhDzoV6GxjL8mXD9XyOcWGEZmVAfk4HUecvRa/hWRpgtK4j84Q4xHggCRawAA" +
            "AABJRU5ErkJggg==",
        "fedora" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAELklEQVR4nMWYT27bRhTG3yMjaWVZPYHppeMWVU5gyWmB7qqcIPQJEksN0J3VXYHW" +
            "jnMCOyeItAuQxKZPEBlI7KXkE8QysrERcvINRQojicM/ouT8AIJvbHLmm/fezDyRaU5+qb/YctmtEVGVBFuCRBX2GCbuEYsBEfXYNLuf3/3Xg52Z" +
            "TAKrf/xt3d7dPSNBDTQtysaAmDqlYvFV7+2/A0oJ40qk2mhX7m5uXgpBNi0AZjoulsu7vU77Gs1YEgVuPG412BNHgqiC5sLAwNfC4J3LD/sdNLXg" +
            "OT0Pt5tHYkFe0yG9eXFysAMzEsY1QxBSKa6B5tKByA5CvhMV8kiB8Nyb+xIXIkXCk09gTjAjEOKk52z6ARjMrz6f7D+HOWZCoFwQ5Ik3MHOBTs8F" +
            "css0jB6aJDzP8kaT3sIVj8FP1IWDvkb4eTe86Yt8q3WIAWx1AJWff/ur5rreMRGt4YoEgq6Lq+X1MB/RHrFRbx1jrk8pB8YD81HSiRE4whFEv6IZ" +
            "iRpqX6B/Qtze9WHODZL8HyR5mwJ8IV+/brEQlUKhcKaeHoEnT2FqKZWK6/IdX+DmduvQE+IZzLkprZZ/CsMSTFgKsCiEaffy5OAQls/DerMnUniR" +
            "YSO8zT5uFs0JY1FcnB5UYfpg8I4g+hPmBOoksFu0haA9mDoGl6cH67z5+4uq9839iD/k4Qyd1SgAAr+IiMVmmkb90/v/HQIpBPo5zWkeTMGEQERE" +
            "4DaDKjBVWiEtGLONDEdGUgmUNSI/MHaEEGuE7QYPzXhZBanThcDWx+licw5SCZyDM15QZ8sSSFkFXuEVh0elvA/y1ybyV1yNAmReUwDCWkGu2US0" +
            "iiszaQVeIcHtMMFV8L5DQBU4jRSMiezBzEyiQEai4my0w/1rGrzvEIgTuLndtFEsHMHMTKxAiDuHuNq0OHlSuLfuGkxyyTvEIhuqAuUvPtx8XFNU" +
            "0qzYKOT4sQIR1vG+Jdl83HoqPAFBM4MtZZFAYFcrEP+cPL7i82gpAiFiVy9QqU5kZXI7vPkCU8dSBPpHnbYzpbJNUWkvQ+AV+rS0AtX8S6rfkA5d" +
            "pEMDpo+uzyyMyy1dZxEhHpBus0WuhLWeXOGoBfswczEuWLUCcbBfnO4/gumj28vgvXN4rwrTR/dcFkLvwSStQIkaZkkQ6jbh15kUxsxOobzSVvdJ" +
            "9NfHzaL5GaKwtcI+YwVKLxZXV+rhw0lgKzrCVmRTHpTFKYkVKEkrEuL2IK5NOVBDG5IoUMLkf4lql1ZWXk8LHYVd7KGuqVEOMEYXudyAOUEqgZOw" +
            "QwGMQhcvV2DmQorDmW9PT14yh8DFEhVWFSnQIaxKXPdN7GeSEN7Ybj4nQS9h3xvSa9Pbkw6EHytwMb/skriCsE6hWDiUJwSlxBcoCTzZgLmFKzfo" +
            "+By3gWByDNN0kj4q6fgO/o8x2ulrEn4AAAAASUVORK5CYII=",
        "gentoo" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAFq0lEQVR4nLWYT04bSRTGv9cxjpUgxXOCeE4Q5wTj7CCbOBKMZoc5Ac7WINFoAtuY" +
            "E9DsRgEJ2AzsaE4QzwmmOcGABCMw0JXvdXcZt/82YH5S0dXV1VVfv/fqVWHBA5n/2Ci/zueDqysUb3FbyiEX2Oud0y6yC/S5t++esfpkMgmsVd2i" +
            "FSRO+A4GFQOUYFDm4wTxAePnkN8GUbEvwvzZX0dugCcgLCOx4u7QXqWoGjLAQb0XyK+xCv2o6UKu9ViLCstAVNhlu10yoVOEhHu0VpHND4KDe68L" +
            "+S8XV7dl3mL36KuPB8Ix+lFxvODiqr3Ei4unIDhzjNRfFaYOLq/aVQref4g1+wSqOLUcQixldWkWRLD/+mV+8f/r24qRMNj5e6PF5rH0CZybWakI" +
            "woVJirNwsgAOPrMKGqC8c7ThYQx85x4Vh4jwmH+yssaV6+lq1fdFwqoxqAF4w9IPXS4GX9TVF9c3td3D9SZbh9IR+MeMWwLhaj02QAnZWNs92nDR" +
            "g4YJ49cD8IllIAIsqgXnZxo1FTssLtkvRjuKOGeh4YrNCC33q7Ucc+Aqiw84J3a1zs0se2xbwBA4eSRybna5Pv1yyhskkn1itBNTSXnUgD2c03pF" +
            "XvXj/jVACQkCeJx4kVWKbAQA3rIMRMaI5HNOwO1LjFOi9cq8XWXJBAVG71OE4SUFH0QTz882msZgiU1DsX1VZG9M8plOsFKh5WrThak6Y6eFEV/c" +
            "wxpFurRgzQAlDlfiOBXwfUkmpcA9CqyybSSOOJ+/H37d17H0PSRwnNiCJsQP7fTqZc6/uLppcqIFPhqPSJOuWet2jZ2E4y5x3CabxsPVnTP594UC" +
            "zjRXqli2sjmBbgp498aBs6gP1aoC0zQw7/h4JBwkMIAn8sLfOfzzZO7j8ifmuTo/soIHIf7u0fqH32dXqo7JtXQBcuwYbWQM7rGquNOF/KZaRa3B" +
            "yV3QbSzPjjh4r7uMjceOQCURs8Uq+CAQiPv9aH2bt/YDaBX8xvKMOB80TTF2mzuHG3VhSwp1LXcSDx2Lie8AnhWaPHfxTEI7uXW28WP3cOO9sK2P" +
            "WrwTqLW0vGEBOwZw0ORpeVuDmNbcY/NE4RzRyk+McMwMwTPGCHT7u8WNy2BfAGHnRYpsMW0c4xHnw9HINhdIDYQ70DHnrIwVaFGhodyWQ4Ozxx5e" +
            "R9MtruEi3iwOKLA6VqCKA+EhomKSBTRZ7sWlFmmymoX1oWgs8gIei1ZhTJ3VSbNGK7kgNu5AKCqKRRDWB8NdoMwFEfCY/s1QKyYMJ+6IiFIYwi1E" +
            "oSPb1qIK+/Wj4vRfRi6QLQ1WTJZzwKlqrgPpdivlpMQpfQI74qSti6HMponBxP8PHFPT2OKtztW1V/eLU1IC+ULs1uv2ljHjTyAPQ7b1tKTbp8Z2" +
            "OnQGi1M6AnW16kmC4lyKW2LTpDjnJHUbbzpPyjsiX3TPZW0gfDcmClTNc8lKmhAn3LpqunWBRPEm+EZxRd6mhA+DfeIXtSOT5D5vP7E8lXNaxrWW" +
            "iVyaDptT5rmqjcVRxAJn45MDN+j/kq97Cge0Wt1aLfJMJ4VEnPAoV9VYZH0skUDufZ4G6fzMcstkOKAO4YTpw7XpI4q13jQ1Jt4GISwU2PCZ0Stq" +
            "SbphiU2ZiVIHT94aIiDqTp6EdAwX92R2aS9WoKHZf2EVHDxAcsQaw0m3xTrChEe0e3fSaNjkbzJuVpf2IiwqMGDVVzfHrmk30b9YTllanNHPmal9" +
            "G2NJ/wWOlBZGyxpI3X7AYxEWFegCWOVNZ38ch/5jJKGpGhoPaVIr+KlQE2eI3dNi9S0Hb9JCm9ZCij6/vL57B7kr00oViqqgy1oJ5yxNhkrzse4c" +
            "RCRQ0W2O+6KPbPHXzbMIs3QEKioSoXhZUo3GGLh6R/0yNQlSAi1RcjVhjSJKXWJP2d2HoMUQ6CyS5+Yn8wYAVtckaWEAAAAASUVORK5CYII=",
        "kali" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAADNUlEQVR4nO2XTVLbQBCFu8dyJWERrBs4J4iyIVQ2iBPEOQHODbyHVCkVex04QcwJ" +
            "gBNYbFK2N3FOgDmBlE1CSvJMXvuHAiEbhERFC39Vw1iD1POmp7tHYio5a4F5WQvMS6rAd17g6Jhq+DlFE7kEcHPNkArQh4rVyFTiy75nj+kJwVzZ" +
            "cL2gdhWTYwwakYMhh5gvmNhnS58VLTizwDS2vaBuImpAcBMmjSJ12O+8PKYCYLRUxFN/J9ZrbbSDiWtExmEjfTqGKYS50ewe/WHQsetUANcCxQuI" +
            "O0cx4kyjocfwSBHizaLwu2ePcL0UeZ5iqiNeazDqvrDI8z07xL9yweKpKxh9DiFZDE4FRZUdA8/Cf+JlF/0vLHlERD4WOu5/sbuUEyz24WwfBK4x" +
            "6r0hvYsHx/CyeNgnC2ISybF1EPgbFjWSi54uDCTvXwbmWY0Y1LHaY6Pf4NKvVMm/b7uF7U9BU2v+iuzuYiEhJgorlj6XZ8WmhAOlLCwJo6UiRhCT" +
            "TQKIwe59hm4idXQS8Qm2vY6kPsfQDMM7+CtiR4bNEbwfSswO2/YpxlPBvbeRmPwdk0tg1YPLEHFxxD1mczxo2y0M3QJb3yBDDUy9h9lPyUzj9nTZ" +
            "XHcEiueyeCvJ2/2wh8S5HHbsJq1g7ogWxLZQ6HuKzFG/bfuU4I7APMjidMQXqmpePXSRc4//kFBIS6piBSLLteHesFPLZHe+7R6z+jZobx5h6JpM" +
            "hu5jNhGfZBW4YGs/6ELRGPHo0ZxHGVrGYrsUm920eHoMhQoU4IURal8w6NR2cZkbRiuUmRdxuiAzNyzzMRn0WSlcoDBLFtQ4pCa82UXvK8UhzXlW" +
            "iX8+VPiTCBSkzl1N8I6o0WZvRouT5CYSDtL859XJWZroJxO4imm9xKsdJndRXrAA1EGcKCxntkWHN2so7vm/iKf/RNQ0+HRQVfIgvInT3wzbm58J" +
            "MFopkOSaROThTbwh9RTCXDnL0ZcHEYbOkUItr2tkaFwqgQLqaHejSi1JGPldOoGSQDQhVz4XxKOlEyhAmCfbTKCUAiX+xIMEyikQ26zwKSDfL6UU" +
            "KEjZKbXABWuBeVkLzEvpBf4DA090TC7G58gAAAAASUVORK5CYII=",
        "opensuse" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAE3UlEQVR4nMWZUVLbSBCG/5Zd8GjnBCjvGJxHs1sV5wR4T4A5AeYEHp8gzgmAEwRO" +
            "gFK1ZV5N8Pt6T7DOI5Sl3n8EsseyDBYW5KtS0TMeaX71dPeMEkFODky9DpkeaiR1gfoK1NntEgAygSeBqPdjYIZDbMBaApum7t9reMLBbYVW2ZUD" +
            "GVNsf1u9i8AMJ+zIBedcjRX2oGGXotrYEIm9qv0tLX/LI3SlwEZv70QiNRRXZbNAZFwSPf7bjAKswZJAeq3K5TwDtMXmmyEezKA76tF8FuE1w4p7" +
            "0Om1JoEv+BeKHVpvApf9fNC7O6a5EuEVkyHux40ZNUH+NLvNCOLTq/X4d8VnFMRLIoVXTMPsdaDRV5qPOAKziMsNQiu4SeFNit7BaxHv9Mb87NNa" +
            "YibQEnsRYYumvTAwd/HfdeC9/j2illCsqh6yKxci5U9ZNXNBYJEcmFobfNH1xcr4pnf3kcYCwutNoWe5KtOOQhhCWmHXSkTQG5iRgUPhAinIf5Bw" +
            "n8FfVfVuk2VjvxVqVHHCZia8Z7IlpY9uIS9MoE0a1elXmk0swK1OwCS4u2RjORlTiMgxY/8cTxQi0IqDhtd21+EEV1zOgMkyUStW9YhDFiZumN2A" +
            "Wf+Z5hIUNBz0Rp9oxrC9OY1u7R9AfVdEghWvmF5S0M62lO3yjW1dDRXX/DkTjvvAcROamwu02aqqZxC54DK2QRhvjMPpEU3wcHBxj7AO1e/umOe8" +
            "yHF/cdwlrc0FNkztnJMflQRfkgOAOzm9ekWvthrdXbVJwF3jA7s5ptbifd9pLuFmcwECH8W4yxJPDu1YQUDJ2ExOxt30RrM5OW5CkRWaizi72Gzw" +
            "a+Ek55xkwYNZHHRr/6noL07s44nkXpqL5BXImKom3kkzi0EgoHe+8O8SszEyj0ELBbaQtcx5BdoHieKQRfQ0S+iB2R2qYp+P63O7OmXXjKd7z2wJ" +
            "YhjEWQwH/j6hyArNOXkFWhhDY1GpqCfmpvvzG7tmPJaSMHicSMZ8aKDAhLWwyb91DqHzlkuQhd69pHcPac55jUB6yaiiS5MsH9sZBjzNhAbpmOJk" +
            "JcC4Y1343D6fe0JzDu/JLZACqveYDsGCy2ZCwOTouZPbcVNMY6+VUR6nlzTBjlv1abFRmeGStPnQDt96HzMk+bS8WiUowQpjET9BJB0bl+xapohC" +
            "bberiEeodPzwgUOFBJ4nQ090jCdCZTzyY58v12LzEZELtpupVSl2q6NHfB6j2gq0kZpoJRS2jZKhiHFcHx1Pcnlvubx1mjEbC3Sx2QxMW0rdfHSd" +
            "CVPhjL8AHbI9BnBJYQGFTWizMizXwXS2FyowD/T84lekhS/DF/CTF7D8FoE2fkOVM3rWhwOXt8flNXB4V4F/9PaOoihqAzYEUvAfCVj7fKR4c4EH" +
            "vdohIrRoMjbnyZBmrc9OxsXsoOlSEglASlHp1o0PF5sgJS+sTJXJEanvbnMvss6HO8XZr65AFwrwOyCLJ5w0M4GWdxf5gjjLgkCLFclNv4/0pl8w" +
            "WRmbxZLAhPj7FWootMJmcTBbS9x13APGc6wUaKE3fXrTitzcmyzCTJz+Fsr9VYmWxbMCE6xQxmaHh4A2xebzKD0GeP1teOd5hCUIr1zYcmL3W95a" +
            "B/jfEOmE4mHTfs3xZQKBF2TVtjz8Dz26mUdiBsZUAAAAAElFTkSuQmCC",
        "rockylinux" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAADAElEQVR4nM2ZQW7aQBSG3wOkVEqlZgFVdyUnKD1B2xOE7Ew3hRMk2YNqKezTnCB0" +
            "07Crc4P0BKEngOyqkgWRUimVIJP/AWNBMGbGDJBPGumNkexPb/xmxgNTQnL+54LqP+wRcQE3yStSBVwOYeKWIuoQqRZnUhdd/0eLEoB7m/PG9/KD" +
            "AR/goUWlKE8WMIssB+m0Ov3jNxGbwWgLyfvlnX+D+xNIlckBkG1sp18cdfxGD91YFgq+rpaKD0RnyNoOug7hXoqo8rd+HqAzl1jBXM07c5W1eUg2" +
            "u8fNCsJIGG0GGdK7/n/JWhHdNcDBy8xWJWrIIwWz1dLP9clpOLipn+8jmGJGcB3DOg9MTafd+vkhwpApwVFBKGRvc6SI9ycLJxQcv3dtDO0OuhuE" +
            "e3gfd/X7GArmql5DEX1BuHEg9b1bb5YJIB6tEP0+tRE+GzIZ2pUVZyiYq5a+YS09QPhs0AUzEqx5bVRunlbLLdorNCMwgXcwge/yeFdyhWsrAw+r" +
            "UDrVwnMuyUYyk3rP2arnE9FXtJUgcshEg8A4GZdkKsl8xNmaF5CiPXSdMymnsZJkumAUyBUKpICuU6LkNKaSKJSWDLFC7JQ4OY2xpGtBEzmNiaRT" +
            "QRs5zSJJvINeC4bvEC9FEjlNjOS1ZPCSiD6gJWYZOc0cyV9LTzOmcrJb0juUecxIyjSTrZUOSakTdK0xlcNSekaKC9uZrU9WkjJRJ93J2MhhnS8T" +
            "kHnNRhJL3UdGH7sZu0JJIqexkZTTiKEgCsUnw/V4GTmNqaQwFJQX+K5/3yEZ9xhcyGlMJYeCwqIsupTTmEiGgnFZXIWcZpFkKChEfXauUk4TJzkl" +
            "KEwO9TrkNPMkZwQFWV3wQ7AuOQHPCz81J8H15LiSg8XFzXGziGiGxIKu5CAQmTkNfrfHkdwtzmHKk+cwUVgLupBDQZyiIPynBRGFlWB+NFceIiwT" +
            "0Vs0G67RGjjSaMiRBhnCaImQxRw7jiLuUGCcSqgnmw3c+LfC6QApkr8hAln4cdmaR7x/vDp61PEbAAAAAElFTkSuQmCC",
        "ubuntu" =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAEeklEQVR4nM2YQVLbSBSG/wbCLEIVZpEhu4gTIE6Ac4J4qiA1O5wTYE4Q5wQ4JwB2" +
            "UwMLcwLMCfCcIMouJAvsKmZBQlC+ZyxFtiTLJiUqX9Wrfi231H+/ft1tyemR+bzt+XS6vDCvjyv/BIEKoO2v82Xb2wwlPwxV4YGVO3zK89WToKkh" +
            "l1ve29Cp7kJ5+kl3Ttp7dhJ0lIPDHsSnLe+Vc6opxBCFjcBvG38eB11cXW57B7SrKwfavqHtoTKYWeDn197OXajmWCTGOSV6NUqLXFPSW2wiiIwH" +
            "lMRhU3H1t+fd3OqAG6oqgM7iiCDwiqKCFREPKgn9FXP52qvpTge4FayQOeml5dWXLa9KPp5xaRp6CFyhHKFQIKuuTvIf4ObRx9pErcO0BwtL6q4c" +
            "Bj2uaUaBQmBKT+pCkoninP7j5taTp2pHgsaZUWAfgRXKEegjm0kPJ1rvEdbME5aEHLQ2y1gRRwisa4xMgVd1r3Lzvy6YMk+j9MmvmuWXpoTtqOGk" +
            "fdxJ9BcX5NvGbX0nB869aQZTKzUUap3qT+b01+q/QRtvJojioaQdLIs+M9JIrPom9SCqZwpMYis4vFNjzukwuukh2HMYcBNLDvqUyDUscgICY6fR" +
            "BW5vcUlrFslCgY/FUNwZbgVjHNp7fhK0RgTaKUGjKuYJiFqbxXBkI6FaGnYIfL3VB9yYkGl+fhysOXxZYn69Hqj3sXF65N6bh+TeLLCYOojZxI1x" +
            "ThtcIz+2PJt3H8vFGpODXdxSYIrrzNwBbgx9vncob6Byn3oRXfapDcpSyJpm6LppohfBiEqNIlp6FMtYjAkMKaeCTXrwJ0AlwWym8/C3F5h1MQ82" +
            "1bVoUy2DLC0ua/VkEfKOwcZZVYlkCsQsOdsUr7A8+kTPLzN6BjquKCrYPfd/6e4hki0iuYs7QkjkOFHsMO9SLQ369+n/AjfJaSzQsL2I944aFytU" +
            "bVF0ylwUSZjeBv3u48YQnD2u/R582vY+uFCeEpBWa44yF4vot++D3Dwvc4qZ3vRCJf9WjwM/JZBEbSr9HlvqMZcl0A1fXVMCh/9sAo0dOfAOkU3N" +
            "yPB5u+HoZ4+ekw6fLOndyvCvHCJbiNzFtdz7yJbmCRyWIieK8ag0JUNxZ7g+liLkP98f83oZbV8slABBL1id8asF9Wz4ntJlKOu4I8wikg7P6KCq" +
            "ycTpQxRtqmvUa1QHcH82NPZp3FF6qu2u9uK89qKRZzG8/wK3kGjQFnGqiqbdyBVoTHo3BntIi63gKEtoXprkcETU6spgokBjKLKNu4zl0cXanDid" +
            "Z8fBOf5MAkO2MRZFVRk4rBCbLj65tWn8gupEiATNZhMIp9xXo0wxeNg0WH6wIlu4O1guTPmaTfkw8mdcKiTKQWUwtcAI6/i71OTGTaopQs5PpssG" +
            "Yqu4k9cuIkzseVk47EEMj8EGHVTpZZ1LA0Lb255qw1aiRf3mmhef/NSwzx5VotfFz4R7fx0Tcnstn8j6PLBCp+2oU/stJzWOSIempYMmwPMeD0sP" +
            "QfIjZxE/ANrZCEvrwhAOAAAAAElFTkSuQmCC",
        _ =>
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAFhUlEQVR4nMVYXW7bRhCeIRnARmOYfrLaPliBHKAPViydIPQJYp/A8gkkn0DyCSKf" +
            "wOoJKp/A8glKVH4oEBtSHpraT5XhFGlRUdNvqJ+QskiRdJB8AMXd1e7stzOzM7tk+gLIbe84IlyFsJKQ5GkCJm6trJnHfdcdoJoJkPk05ArFM5Cq" +
            "UBSY3NXn1l5Wkk8iCM01RKiOYiygyZ9vb7oVyoAnEdwsFP8iEhvFpeBn1ovb390+pURmgj++LJWGo+GvKCYCG3x0+67bopTITBDmdWDeCwh4L8TQ" +
            "oqyj2QczXZJQXoi2UPWBtpPb66sGpQTkZ8P3269qIqPa7c1VPvdTKS//DXtoViJ7INLJl0r2p4/DDgntolnbL9HuUEpkJvhDobg/YikxGQOhkYum" +
            "hhDZd9dXJfVNk+hoZJAtIznDf1+foJqYiBzSR7iHNwvJgA12lRQInRjCrkfyC/77RgSFz0Dq3DKsFgGeSQO8iIbDigjZEL9FJPto+TYEhaiJIOws" +
            "CsLqg/88eE0hOUT16xNUH/SYKqZQ68NNt42mGTQE+doca7KOJoAHdzfdDRRSITPBzcJOE68qNHOCd8dka+DJ0EaZ/PLIqwrJPapVPD7gCuU/3rku" +
            "ionBeDIBObgnLPcWWxUQ2yfLapke2Si/gdY2kDmamjlyhZ2+zOIht6HFAxQSIxPB3MtiRXcqHOv87rq77/vb394+C9tiGW0lRhNMNY3Hh0l8MO8S" +
            "cUhNUMl8evB62J22wcbxn9e/NdEcCfXHcErkAT8zy8FFxCE1QezeC5jQIWB1zdpYtIPnsbm949Iko/hIcQRLRRDkGiBXRxEjx+ZFaSlmLkF8D82v" +
            "owkTcwtHsCMUY8F4EuGzqcaTpPUl3SwYK7qxptpMIiMxQWgPpuUy5ughp23oIYFSAOPH2ofmSeQNmjA593ElKMeZOhHBqYkQ8y4xyWvk29Rnu8nm" +
            "6hPUT5AzJblsoyUjqDFPL0P+6slBLLPRnBozLRKd4qniAQHuwxdfoLgQjCcWEOpA6IWSg2l30XQJgRXKgOm5EZY4gbvUoMx1NMdmmOUEC8UWtHc4" +
            "Fkr1JI4dBw05mFTH68Jf4421R5+20TceINgDwbwK0VWvrpn5OKdeBj2Js0jfY6mTUAlNitO7m6sa3o+wlCBSleClOIW/2FnNq9BQhVz9FgsdMIuL" +
            "pj1RLcJ9omJqCoIQmiJFzWOyi8/gd5+JIKPg5z2TuJlM7K945NUQ+1pCvlNvsWUdZCGJhTbxUlTxzACr9MmAD0aErUiC4xUPG0Hf2Nwutgkm0QtR" +
            "mo3iL5S8EsH3YNILNPnQGKinHz3Y4gzZXrSTHxFUYv9+HFVwU7NXnlvN4IaYhgkUMZKb8JtjlJZCN4YSUc1r2MJNsDSt0wRobywyc4igklOt4ZTS" +
            "CBILYmIq30yMnb1I6DyiJg8iqk+IIDo5BKBjhyIwXoSmLA2yye4ZuqigqyxC1NyPCKr643Kjwr8w+fddvk8SFyG3gYkbtASa81e+M9tBeSGCisTC" +
            "0C/KseeRRIMKtY5eHYI7OkRwutuCHeKgu5otsxZ09iCwCIeI6vjCcLps1/vkHry3pmGeBhcdIgiBDb2dRU04D/R3NGwglrUEnzxY/OyADw6MkDKq" +
            "0CSVQXuheeYBOXXE2bLFZiNIThEaqL6FD0K7MPEJqokA8wlekWB8nos63PoWk2ETRXWrDi0AxoehJPWLAdKPjapAHX2Dqf3hunuOegg6wVCGLYjp" +
            "o7+LuNMnBGOi8aUKY/OCL2D6xQu1EHSsZimcqGvBTTGPRwTn4QvSi/l40gsM6ZBCOI+fvWWHB5jPQd9D9DtC1Ueu8OoQiaAM09dQjQXjSQx/sjFR" +
            "jMRJOOFmUqvAdZSMwNfuEeDbScf+D+uU/0dkUslhAAAAAElFTkSuQmCC",
    };
}
