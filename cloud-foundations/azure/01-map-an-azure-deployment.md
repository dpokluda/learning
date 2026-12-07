# Azure foundations, chapter 1: map an Azure deployment

Suppose your team inherits Bookshelf, a .NET API that reads a catalog file on `GET /books/42`.
The architecture review shows three boxes labelled *production*: a subscription, a region, and a web app. Only the last one runs your code.
The subscription describes a management boundary, the region describes physical placement, and the web app supplies an execution environment.
Reading an Azure diagram gets easier once you know which question each box answers.

There are also two paths through the drawing. A release creates resources and publishes code. A reader uses the running service.
They touch different endpoints, run as different identities, and can fail independently. Start with familiar compute, then change who operates it.

## A first deployment you could explain to someone else

Imagine renting a computer on which you can install the app. In Azure this can be a **virtual machine** (VM).
It has an operating system, memory, disks, and a network interface. You don't own the physical computer, but inside the guest operating system it feels familiar.
You install .NET, copy the app, and configure it to start when the VM boots. Someone still needs to patch that operating system and deploy new versions of Bookshelf.
Putting it on a VM changed who owns the hardware, not who understands the application.

Now another choice: put the JSON files on the VM's disk, or give them a home independent of the machine.
Use **Blob Storage** for this example. Create a *storage account*, create a *container* called `books` in it, and put one object named `42.json` there.
A blob container groups stored objects; despite the name, it's not a place to run a program.
The API no longer opens a local path. It sends a request to the Blob service, gets bytes back, and turns them into a response.

```text
Before: reader on laptop -> process -> local file
After:  reader -> network entry point -> process on VM -> storage endpoint -> blob
```

Separating the two gives you a real benefit: you can replace the app host without moving the collection of books.
It also costs something. A local file read became a network call that takes time, can be denied, and can fail independently of the VM.
A working API process is no longer sufficient evidence that the site works. A good test from a reader's point of view is still "can I get a book?"

## Why not use a managed host?

You can. With **Azure App Service**, for example, you deploy the web app while Azure manages the underlying host operating system.
It is a different division of work, not a different kind of book request. The app still has to listen, read the right blob, and handle a failed read.
Choose between these two hosts by asking what control you need: maintaining a guest OS is useful if you must configure it, and unnecessary work if you don't.

**Try it.** A developer proposes fixing missing book descriptions by moving the API from a VM to App Service. What question would you ask before choosing a host?

<details><summary>Reason it through</summary>

Where is the authoritative copy of the book, and can the running process read it? If `42.json` was never uploaded, changing the host does nothing.
If the file exists but the current VM is routinely stopped at night, a hosting change might address availability, though you'd still have to give the new host access.
The symptom is the same to the reader; the responsible component is different.

</details>

**Next:** [Build the environment](./02-build-the-environment.md). [Book contents](./README.md).
