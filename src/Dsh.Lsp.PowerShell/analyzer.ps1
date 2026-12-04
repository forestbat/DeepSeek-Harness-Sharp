#requires -Version 7.0
# Dsh.Lsp.PowerShell 的分析器: PowerShell 自带的解析器 (System.Management.Automation.Language)。
# 请求从 stdin 读单行 JSON, 结果写单行 JSON 到 stdout。
#
# PowerShell 没有静态类型系统, 所以这里给的是脚本真实的词法/句法成果:
# 变量作用域、命令与参数、类定义与类型约束。

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function ConvertTo-Position([System.Management.Automation.Language.IScriptExtent] $extent) {
    if ($null -eq $extent) { return $null }
    return @{
        start = @{ line = $extent.StartLineNumber - 1; character = $extent.StartColumnNumber - 1 }
        end   = @{ line = $extent.EndLineNumber - 1; character = $extent.EndColumnNumber - 1 }
    }
}

function Write-Result($value) {
    $payload = @{ ok = $true; result = $value }
    [Console]::Out.Write(($payload | ConvertTo-Json -Depth 40 -Compress))
}

function Write-Failure($message) {
    $payload = @{ ok = $false; error = $message }
    [Console]::Out.Write(($payload | ConvertTo-Json -Depth 5 -Compress))
}

try {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw)) { throw 'empty request' }
    $request = $raw | ConvertFrom-Json

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($request.file, [ref] $tokens, [ref] $errors)
    if ($null -eq $ast) { throw "the parser produced no tree for $($request.file)" }

    switch ($request.kind) {
        'scope' {
            $functions = @($ast.FindAll({
                        param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
                    }, $true))

            $scopeOf = {
                param($node)
                $current = $node
                while ($null -ne $current) {
                    if ($current -is [System.Management.Automation.Language.FunctionDefinitionAst]) {
                        return $current.Name
                    }
                    $current = $current.Parent
                }
                return 'script'
            }

            $variables = @{}
            $order = [System.Collections.Generic.List[string]]::new()

            foreach ($variable in $ast.FindAll({
                        param($node) $node -is [System.Management.Automation.Language.VariableExpressionAst]
                    }, $true)) {
                $name = $variable.VariablePath.UserPath
                $scope = & $scopeOf $variable
                $key = "$scope::$name"
                if (-not $variables.ContainsKey($key)) {
                    $variables[$key] = @{
                        name        = $name
                        scope       = $scope
                        definitions = [System.Collections.Generic.List[object]]::new()
                        uses        = [System.Collections.Generic.List[object]]::new()
                    }
                    $order.Add($key)
                }
                $entry = $variables[$key]
                $parent = $variable.Parent
                $isDefinition = ($parent -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                    $parent.Left -eq $variable) -or
                ($parent -is [System.Management.Automation.Language.ParameterAst]) -or
                ($parent -is [System.Management.Automation.Language.ForEachStatementAst])
                if ($isDefinition) {
                    $entry.definitions.Add((ConvertTo-Position $variable.Extent))
                }
                else {
                    $entry.uses.Add((ConvertTo-Position $variable.Extent))
                }
            }

            Write-Result @{
                functions = @($functions | ForEach-Object { @{ name = $_.Name; range = ConvertTo-Position $_.Extent } })
                variables = @($order | ForEach-Object { $variables[$_] })
                errors    = @($errors | ForEach-Object { @{ message = $_.Message; range = ConvertTo-Position $_.Extent } })
            }
        }
        'commands' {
            $commands = @($ast.FindAll({
                        param($node) $node -is [System.Management.Automation.Language.CommandAst]
                    }, $true) | ForEach-Object {
                    $command = $_
                    $parameters = @($command.CommandElements | Select-Object -Skip 1 | Where-Object {
                            $_ -is [System.Management.Automation.Language.CommandParameterAst]
                        } | ForEach-Object { $_.ParameterName })
                    @{
                        name       = $command.GetCommandName()
                        parameters = $parameters
                        range      = ConvertTo-Position $command.Extent
                    }
                })
            Write-Result @{ commands = $commands }
        }
        'classes' {
            $types = @($ast.FindAll({
                        param($node) $node -is [System.Management.Automation.Language.TypeDefinitionAst]
                    }, $true) | ForEach-Object {
                    $type = $_
                    $members = @($type.Members | ForEach-Object {
                            $member = $_
                            $typeName = $null
                            if ($member.PSObject.Properties['PropertyType'] -and $null -ne $member.PropertyType) {
                                $typeName = $member.PropertyType.TypeName.FullName
                            }
                            @{
                                name       = $member.Name
                                kind       = $member.GetType().Name -replace 'Ast$', ''
                                type       = $typeName
                                range      = ConvertTo-Position $member.Extent
                            }
                        })
                    @{
                        name    = $type.Name
                        kind    = if ($type.IsClass) { 'class' } elseif ($type.IsEnum) { 'enum' } else { 'type' }
                        isClass = $type.IsClass
                        members = $members
                        range   = ConvertTo-Position $type.Extent
                    }
                })
            Write-Result @{ types = $types }
        }
        default { throw "unknown kind: $($request.kind)" }
    }
}
catch {
    Write-Failure $_.Exception.Message
}
