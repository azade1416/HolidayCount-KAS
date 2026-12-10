# HolidayCount
HolidayCount is a web app where employees book holidays and the accountant approves them. The app counts the holiday hours each employee earns and uses, following the company's holiday rules. The client is built with React and TypeScript. The API is built with ASP.NET Core (.NET) and uses a PostgreSQL database.

## Team Responsibilities

•	Kyrylo: Backend development

•	Azade: Frontend development

•	Samuele: Security implementation, tests, CI, deployment and Lighthouse

## Security policies for who can access what (authorization)

Users sign in with their email and password. The frontend directs each user to the dashboard for their role. The API validates the JWT on protected endpoints and checks the user’s role where required.

Employee

1.	Book a holiday.
2.	Request a cancellation.
3.	Calculate their future holiday balances.
4.	Request a transfer of unused holiday.
5.	View their own balances and working schedule.
6.	View announcements.
7.	View their own and their colleagues’ approved holidays in the calendar.
8.	View the history of their holiday requests, cancellations, and transfers.

Accountant

1.	Approve or decline requests.
2.	View the employees’ holiday calendar.
3.	View employees’ holiday balances.
4.	View the history of completed requests.

Admin

1.	Manage users through CRUD operations.
2.	Manage holiday presets.
3.	Manage public holidays.
4.	Manage announcements.
5.	View working schedule history.

## Current Project Status

The three dashboards are implemented and connected to the API. The app supports holiday, cancellation, and transfer requests, as well as holiday balances, a shared calendar, and admin settings.

### Known bugs:

- If requests fail to load, the Accountant dashboard can show “No pending requests” without an error.


- If the Employee dashboard fails to refresh after saving a holiday or cancellation request, it can show an error even though the request was submitted.

## Deployed System

•	Client: https://holidaycount-client.fly.dev
•	API (Swagger): https://holidaycount-api.fly.dev/swagger

Both apps run on Fly.io, and the database is PostgreSQL on Neon. We give the login details for the test users to the examiners privately.

## Testing Strategy

We used both TDD and test-last (TL). For security we used TDD: we first wrote tests that failed, for example "a user with the wrong role gets 403", CORS, and "the client cannot choose the hours", and then we wrote the code that made them pass. We used test-last for some holiday features and for the E2E tests. For some later holiday fixes, we wrote a failing test before fixing the bug.

•	Unit tests (xUnit): holiday rules and accrual calculation, JWT key and token, password hashing.

•	Integration tests (xUnit with Testcontainers, which starts a real PostgreSQL database in Docker just for the tests): 401, 403, 404 for other users’ data, CORS, input validation, one deduction per approval, accrual, holiday debt and database updates.

•	E2E tests (Playwright): login for each role, login with a wrong password, and the full flow where an employee requests a holiday, the accountant approves it and the balance goes down.

•	GitHub Actions runs the backend tests, the E2E tests and the frontend build on every push and every pull request to main.

## GitHub Kanban Board (Halfway and at the end)

![GitHub Project board.png](docs/images/kanban_inprogress.png)


![GitHub Project board 2.png](docs/images/kanban_final.png)

## Sustainability – Lighthouse Before and After

Before: SEO was 82. The site had no real robots.txt file, the page had no description for search engines, and the browser could not save the JavaScript and CSS files for the next visit.

![before.png](docs/images/Lighthouse-before.png)

After: SEO is 100, and the page fills in faster (Speed Index from 2.3 s to 0.9 s). We added a robots.txt file and a page description, compressed the files, and let the browser keep the JavaScript and CSS files for a year. This way each visit downloads less data.

![after.png](docs/images/lighthouse-december.png)

## Further Work

If we had more time, we would focus on improving the layout and making the user interface more visually appealing rather than adding more features. We would also:

•	Deactivate users instead of only deleting them.

•	Return all API errors in one format (ProblemDetails).

•	Add E2E tests for transfer and cancellation requests.


## **AI-Generated Files**

During development, we used GPT, Codex, Copilot, and Claude as supporting tools in Backend, Backend.Tests, Frontend, e2e, and .github/workflows for inspiration, code suggestions, design, testing, and simplifying and modifying code. These tools helped us explore different approaches and provided initial drafts, which we reviewed and adapted manually to fit our code structure and project requirements. The final decisions remained the responsibility of the group.

## **AI-Assisted Feedback**

AI provided valuable feedback. For example, for the presets, we thought we would need Effective From and Effective To to make it clear when the new rule would be applied, but GPT suggested keeping only Effective From and said:

" Effective From is enough for this form. A rule stays in effect until a newer value for the same setting takes over ".

Also, for the system parameters, we were wondering whether the admin might need to add new system parameters instead of only using the available ones. However, this flexibility would make the backend more complicated, and for simplicity, AI suggested keeping fixed system parameters and allowing the admin to change their values whenever needed. Therefore, we avoided implementing that feature.

Samuele used Claude to review his teammates’ pull requests before approving them. Claude compared the changes with the exam requirements and our security rules, and Samuele wrote the problems it found as review comments.

## **AI-Assisted Brainstorming** 

AI Disclosure – Frontend (Azade)

AI is really useful for brainstorming and troubleshooting. As for public holidays, I had a general idea of the layout, but I was unsure how to design it in a simple and understandable way. By asking AI, I understood how it could be designed and how to separate public holidays from company-specific holidays.

One of the problems I faced was that I created two tables on the accountant page, one for approving and declining requests and the other below it for showing the history of approved or declined requests. However, according to the requirements, the accountant also needs an overview of each employee’s holiday balances to know whether to approve or decline a request. I didn’t know how to implement that without making the page crowded, but AI had a solution, which was to make the name of each employee who requested a holiday clickable. This shows their holiday balance in a small, simple dialog without making the page more crowded.

It is worth noting that although AI is very beneficial, it can also be misleading. AI tends to produce unnecessary ideas and long texts and add optional features without the user asking for them.

Therefore, it is important to review AI's suggestions, correct it, and even challenge its reasoning, after which it kindly apologizes.

AI Disclosure – Security, tests and deployment (Samuele)

I used Claude to check the state of the project and to brainstorm the simplest way to build it. The goal was a product that works and is secure, without extra complexity that could cause problems later.
For security, Claude helped me choose which attacks to test on our API: no token or a fake token, the wrong role, opening another employee’s data by changing the id in the URL, and harmful input. For the deployment, it helped me plan the setup with Fly.io and Neon and how to keep the secrets out of git.
I also used it to plan how much time each issue needed, so we could share the work well in the team and keep a good pace.

AI Disclosure – Backend (Kyrylo)

I used GitHub Copilot to help fix a bug that allowed leave requests without a valid holiday account. It helped identify a legacy path that trusted client-supplied hours and bypassed balance checks. I reviewed the fix and updated the authorization test to focus on ownership.

## AI-Generated Text

AI was used to improve some concepts and wording and to correct grammar. When we write the text, we know the idea, but in some cases, AI helps us explain it more clearly and express it in a more advanced way.
