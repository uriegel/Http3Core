# Http3Core
HTTP3 Core Library

to serve HTTP3 add this in your HTTP 1.1 server

```
async Task<bool> SendUnderConstruction(IRequest request)
{
    request.AddResponseHeader("Alt-Svc", "h3=\":443\"; ma=86400");
    await request.SendTextAsync("Under construction...");
    return true;
}
```