---
name: csharp-lang
description: "编写和重构 C# 代码时的语言规范，涵盖新版语法选择、属性与构造函数、类型与内存抽象、异步与集合、字面量与可读性等规则。在写 C#、审查或重构 C# 代码，或需要确认该用哪条 C# 语法时使用。"
---

1. 使用getter/setter操作属性时，应使用`field`语法，示例：
    ```csharp
    // With C# 14: use the field keyword
    public int MaxLength {
    get;
    set {
    ArgumentOutOfRangeException.ThrowIfLessThan(value, 0);
    field = value;
    }
    }
    ```
2. 一个方法最好不要超过20条语句。
3. 用插值字符串代替字符串拼接（因为C#编译器对此有优化）。示例：
    ```csharp
    // GOOD
    string result = $"Welcome, {firstName} {lastName}!";

    // BAD，是字符串拼接
    string result = string.Format("Welcome, {0} {1}!", firstName, lastName);

    // BAD，是字符串拼接
    string result = string.Concat("Welcome, ", firstName, " ", lastName, "!");    
    ```
4. 对于小型、频繁传递的不可变数据，例如坐标、颜色或日期范围，使用struct/record struct代替class。
5. 若初始化逻辑平凡（或者说仅起到字段赋值作用而无其他逻辑），优先使用主构造函数（primary constructor）代替一般构造函数：
    ```csharp
    // Before primary constructors
    public class OrderService {
    private readonly IOrderRepository repository;

    public OrderService(IOrderRepository repository)
    {
        this.repository = repository;
    }
    }

    // With primary constructors
    public class OrderService(IOrderRepository repository){
    public async Task<Order> GetOrderAsync(Guid id) => await repository.GetByIdAsync(id);
    }
    ```
6. 对于无法直接编辑的第三方库，可以考虑使用扩展块（C# 14引入）和更早之前的扩展方法：
    ```csharp
    // C# 14 extension block
    extension(Order order) {
    public bool IsOverdue => order.DueDate < DateTimeOffset.UtcNow && !order.IsCompleted; 
    public void MarkAsShipped(DateTimeOffset shippedAt) {
            order.Status = OrderStatus.Shipped;
            order.ShippedAt = shippedAt;
        }
    }
    ```
    但不要给你能直接修改的类添加扩展，这属于逻辑浪费。
7. 在泛型类或方法中，不要与 object 类型进行来回转换，而应使用 where 约束或 as 运算符来指定泛型参数的确切特性。例如：
    ```csharp
    class SomeClass {}

    // Don't
    class MyClass {
    void SomeMethod(T t){
    object temp = t;
    SomeClass obj = (SomeClass) temp;
    }
    }
    
    // Do
    class MyClass where T : SomeClass {
    void SomeMethod(T t) {
    SomeClass obj = t;
    }
    }
    ```
8. LINQ表达式的返回结果应进行物化，例如：
    ```csharp
    var query =
        from customer in db.Customers
        where customer.Balance > GoldMemberThresholdInEuro
        select new GoldMember(customer.Name, customer.Balance);

    return query; // LINQ是延迟执行的，所以query实质上是表达式树，而非最终结果
    return query.ToList();  //所以需要ToList()、ToArray()方法进行物化
    ```
9. 何时使用IEnumerable<T>/Span<T>（栈上）/Memory<T>（堆上）？
    ```
    需要处理数据吗？
    ├── 是连续内存块（数组、字符串、栈内存、非托管内存）？
    │   ├── 方法完全是同步的？
    │   │   ├── 需要写入？→ Span<T>
    │   │   └── 只读？→ ReadOnlySpan<T>
    │   └── 需要跨 await、存为字段、或传入异步流？
    │       ├── 需要写入？→ Memory<T>
    │       └── 只读？→ ReadOnlyMemory<T>
    └── 是离散/惰性序列（数据库行、文件行、无限流）？
        └── 用 IEnumerable<T> / IAsyncEnumerable<T>
    ```

    使用Span<T>/Memory<T>提升性能的典例：

    | 对比维度    | 传统方式                            | Span / Memory 方式                | 典型提升              |
    | ------- | ------------------------------- | ------------------------------- | ----------------- |
    | 字符串切片   | `Substring`                     | `ReadOnlySpan<char>.Slice`      | **4~7.5x 速度，零分配** |
    | 字符串分割   | `string.Split`                  | `ReadOnlySpan<char>.Split`      | **~38% 速度，零分配**   |
    | 数组子集    | `Array.Copy` + `new[]`          | `Span<T>.Slice`                 | **O(1) 切片，零分配**   |
    | 数字解析    | `int.Parse(str.Substring(...))` | `int.Parse(str.AsSpan(...))`    | **零子串分配**         |
    | 小缓冲区    | `new byte[256]`                 | `stackalloc byte[256]` + `Span` | **13x 速度，零堆分配**   |
    | GUID 转换 | `Guid.Parse` / `ToString()`     | `Span` 解析/格式化                   | **40~50% 速度，减分配** |
    
    一些普通操作的速查表：

    | 场景               | 推荐类型                                     | 理由                         |
    | ---------------- | ---------------------------------------- | -------------------------- |
    | 同步字符串/数组处理       | `ReadOnlySpan<T>` / `Span<T>`            | 零分配切片，无 GC 压力              |
    | `stackalloc` 缓冲区 | `Span<T>`                                | 唯一支持栈内存的类型                 |
    | P/Invoke 同步调用    | `Span<T>`                                | 可直接映射到指针                   |
    | 异步 I/O 缓冲区       | `Memory<T>`                              | 可跨 `await`，再转 `Span` 处理    |
    | 类字段保存缓冲区         | `Memory<T>`                              | `Span` 不能作为字段              |
    | 数据库/文件行遍历        | `IEnumerable<T>` / `IAsyncEnumerable<T>` | 非连续，惰性求值                   |
    | 需要 LINQ 操作       | `IEnumerable<T>`                         | `Span`/`Memory` 不支持原生 LINQ |
    | 不确定数据是否连续        | `IEnumerable<T>`                         | 最通用的抽象                     |

10. 代码中的字面量（魔数）应以常量声明封装（若用于日志记录和追踪除外），例如：
    ```csharp
    public class Whatever {
        public static readonly Color PapayaWhip = new Color(0xFFEFD5); //字面量0xFFEFD5用PapayaWhip声明
        public const int MaxNumberOfWheels = 18;  //字面量18用MaxNumberOfWheels声明
        public const byte ReadCreateOverwriteMask = 0b0010_1100;  //字面量0b0010_1100用ReadCreateOverwriteMask声明
    }
    ```
    语义非常明确且不会发生变化的情况也不必封装，例如：
    ```
    mean = (a + b) / 2; // 平均数自然是/2，声明成常量反倒是画蛇添足
    WaitMilliseconds(waitTimeInSeconds * 1000); 秒换算成毫秒必须是*1000，声明成常量也是画蛇添足
    ```
11. 避免使用嵌套的try catch块，这会减弱可读性。
12. 不要使用ref/out参数，这会降低可读性，返回复合对象、结构体或元组。
    例外情况：
    `bool success = int.TryParse(text, out int number); //使用了TryParse或者依赖库里本身就有ref/out参数，需要保证逻辑正确`
13. 若字符串含有大量转义字符，需要用原始字符串字面量代替：
    ```csharp
    string pattern = "^(https?:\\/\\/)(www\\.)?[a-zA-Z0-9]+\\.[a-z]+$"; //存在大量转义字符！需要放弃
    string pattern = """^(https?:\/\/)(www\.)?[a-zA-Z0-9]+\.[a-z]+$"""; //原始字符串字面量用"""开始和结束，转义字符减少很多
    ```
14. async/await用于I/O密集型任务，Task.Run()/Task.StartNew()则用于CPU（计算）密集型任务。
15. 建议直接await ValueTask或者ValueTask<T>，且只等待一次：
    ```csharp
    // OK / GOOD
    int bytesRead = await stream.ReadAsync(buffer, cancellationToken);

    // OK / GOOD
    int bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

    // OK / GOOD - Get task if you want to overcome the limitations exposed by ValueTask / ValueTask<T>
    Task<int> task = stream.ReadAsync(buffer, cancellationToken).AsTask();
    ```
16. 应尽量使用C#新语法或者更规范的语法，包括且不限以下的内容：
    ```csharp
    ValueTuple<string, int> tuple = new ValueTuple<string, int>("", 1); //旧语法，不再使用
    (string, int) tuple = ("", 1); //推荐的新语法
    ```
    ```csharp
    Nullable<DateTime> startDate; //旧语法，不再使用
    DateTime? startDate; //推荐的新语法
    ```
    ```csharp
    if (startDate == null) ... //不规范，不推荐使用
    if (startDate is null) ... //规范用法
    ```
    ```csharp
    if (startDate.HasValue) ... //不规范，不推荐使用
    if (startDate is not null) ... //规范用法
    ```
    ```csharp
    if (startDate.HasValue && startDate.Value > DateTime.Now) ... // startDate.Value > DateTime.Now说明startData有值，没必要再判断一遍
    if (startDate > DateTime.Now) ...  // 正确的做法：只做必要的判断
    ```
    ```csharp
    List<string> items = new List<string>();
    List<string> items = [];  // []比new List……更加简单直观
    ```
    ```csharp
    if (list == null) list = []; // 旧语法，且易读性低，不再使用
    list ??= []; //新语法，推荐使用
    ```
17. C#支持解构元组，错误和正确示例如下：
    ```csharp
    // 错误示例，写法繁冗
    public record Point(int X, int Y);

    Point point = GetOrigin();
    int x = point.X;
    int y = point.Y;
    ```
    ```csharp
    // 正确示例，写法简单
    (int x, int y) = GetOrigin();
    
    // 也可以使用模式匹配解构数组
    if (items is [int first, int second, ..])  {
    // use first and second directly
    }
    
    //对foreach也适用
    foreach ((int key, int value) in dictionary){
    Console.WriteLine($"{key}: {value}");
    }
    ```
18. 不要使用#region标记。
19. C# 15 起，可在集合表达式的第一个元素用 `with(...)` 把参数传给底层集合的构造函数或工厂方法，用于指定容量、比较器等，示例：
    ```csharp
    string[] values = ["one", "two", "three"];

    // 把 capacity 传给 List<T> 构造函数
    List<string> names = [with(capacity: values.Length * 2), .. values];

    // 把比较器传给 HashSet<T> 构造函数
    HashSet<string> set = [with(StringComparer.OrdinalIgnoreCase), "Hello", "HELLO", "hello"];
    // 所有字符串按 OrdinalIgnoreCase 相等，set 中只有一个元素
    ```
20. 需要表达“若干个 case 类型之一”的值时，使用 C# 15 的 union 类型；union 为每个 case 类型提供隐式转换，switch 表达式对全部 case 类型的穷尽性由编译器检查：
    ```csharp
    public record class Cat(string Name);
    public record class Dog(string Name);
    public record class Bird(string Name);

    public union Pet(Cat, Dog, Bird);

    Pet pet = new Dog("Rex");

    string name = pet switch
    {
        Dog d => d.Name,
        Cat c => c.Name,
        Bird b => b.Name,
    };
    ```
21. 需要编译器掌握继承层次的全部直接子类（例如让 switch 表达式对子类穷尽而不必写 default 分支）时，把基类声明为 `closed`（C# 15 引入的上下文关键字，只能在声明程序集内被继承）：
    ```csharp
    public closed record class GateState;
    public record class Closed : GateState;
    public record class Open(float Percent) : GateState;

    string Describe(GateState state) => state switch
    {
        Closed => "closed",
        Open(var percent) => $"{percent}% open",
        // 无警告：GateState 的全部直接子类都已处理
    };
    ```
    `closed` 类隐式为 abstract，不能与 sealed、static 或显式 abstract 同时出现；派生关系不传递，非 closed 的间接子类仍可在其他程序集中被继承，需要继续向下穷尽时就把中间层也标成 closed。
22. 可以用 C# 15 的扩展索引器给无法直接修改的第三方类型添加索引能力，声明索引器的 extension 块必须提供带名字的接收者参数：
    ```csharp
    public static class SequenceIndexer
    {
        extension(IEnumerable<int> sequence)
        {
            public int this[int index] => sequence.ElementAt(index);
        }
    }

    IEnumerable<int> numbers = Enumerable.Range(1, 10);
    int third = numbers[2];
    ```
23. 从嵌套循环或 switch 中跳出时，使用 C# 15 的带标签 break/continue，而不是布尔标志或 goto：
    ```csharp
    outer: for (int row = 0; row < grid.Height; row++)
    {
        for (int column = 0; column < grid.Width; column++)
        {
            if (grid[row, column].IsBlocked)
            {
                continue outer;
            }

            if (grid[row, column].IsGoal)
            {
                break outer;
            }
        }
    }
    ```
    标签直接放在要跳转的循环或 switch 语句上；不带标签时 break/continue 仍作用于最内层的适用语句。
24. C# 15 起，即使目标运行时不支持默认接口实现，也可以声明并调用非虚静态接口成员（例如接口中的静态辅助方法），直接通过接口名调用：
    ```csharp
    public interface IMeasurement
    {
        public static double ToMeters(double centimeters) => centimeters / 100;
    }

    double meters = IMeasurement.ToMeters(250);
    ```
    实例默认实现、static abstract / static virtual 成员以及 protected 接口成员仍需要运行时支持。
25. 内存安全特性目前是 C# 15 的 preview 特性（需要 `<LangVersion>preview</LangVersion>`，更新的规则还需 `AllowUnsafeBlocks` 与 `updated-memory-safety-rules` 编译器特性标志，调用方需在 unsafe 上下文中调用标记为 requires-unsafe 的成员）。
    - 在字段初始化器、构造函数初始化器、catch 过滤器等写不了 unsafe 块的位置，用 `unsafe(表达式)` 为单个表达式建立 unsafe 上下文：
        ```csharp
        class Header
        {
            // 字段初始化器不能写 unsafe 块，但可以写 unsafe 表达式
            static readonly int Signature = unsafe(ReadSignature());
        }
        ```
    - 在 extern 成员以及显式布局类型、扩展布局类型的字段上，可用 `safe` 上下文关键字声明安全约定。
    - preview 下声明指针类型、用 `&` 取地址、`fixed` 语句、把 `stackalloc` 转成指针、对任意非托管类型用 `sizeof` 不再需要 unsafe 上下文；解引用 `*p`、成员访问 `p->member`、元素访问 `p[i]` 和函数指针调用仍然需要 unsafe 上下文。
