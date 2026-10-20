.assembly SharpLabNext.User {}
.class public auto ansi Program extends [System.Runtime]System.Object
{
  .method public static void Main() cil managed
  {
    .entrypoint
    .maxstack 1
    ldstr "Hello from SharpLabNext"
    call void [System.Console]System.Console::WriteLine(string)
    ret
  }
}
