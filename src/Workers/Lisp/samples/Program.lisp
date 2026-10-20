(let ((builder (dotnet:new "System.Text.StringBuilder")))
  (dotnet:invoke builder "Append" "Hello from Common Lisp")
  (format t "~A~%" (dotnet:invoke builder "ToString")))
